using System.Globalization;
using System.Text.Json;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Core.Agents.Antigravity;

/// <param name="Branch">Branch when the conversation started. It is not updated later.</param>
sealed record Workspace(string Folder, string? GitRoot, string? Branch, string? RemoteUrl);

/// <summary>One row of conversation_summaries.db, or the same facts from the conversation database itself.</summary>
sealed record ConversationSummary
{
    public required string Id { get; init; }
    public string? Title { get; init; }
    public IReadOnlyList<Workspace> Workspaces { get; init; } = [];
    public DateTimeOffset? Created { get; init; }
    public DateTimeOffset? LastActive { get; init; }
    public bool? Archived { get; init; }
    public bool IsSubagent { get; init; }
    public string? ParentId { get; init; }
    /// <summary>The conversation from which this one was forked. Antigravity copies the earlier steps, with times and tokens.</summary>
    public string? ForkParentId { get; init; }
    /// <summary>Branch and folder that Antigravity made for a subagent.</summary>
    public string? SubagentBranch { get; init; }
    public string? SubagentFolder { get; init; }
    public bool Busy { get; init; }
    public bool HasDetails { get; init; }

    public string? Folder => Workspaces.Count > 0 ? Workspaces[0].Folder : null;

    public ConversationUpsert ToUpsert() => new()
    {
        SourceId = Id, ParentSourceId = IsSubagent ? ParentId : null, Kind = IsSubagent ? ConversationKind.Subagent : ConversationKind.Main,
        Title = Title, Folder = Folder, Branch = Workspaces.FirstOrDefault()?.Branch, RemoteUrl = Workspaces.FirstOrDefault()?.RemoteUrl,
        StartedAt = Created, LastActiveAt = LastActive, Archived = Archived
    };

    public void AddTo(ImportBatch batch)
    {
        batch.Conversations.Add(ToUpsert());
        var root = Workspaces.FirstOrDefault()?.GitRoot;
        foreach (var w in Workspaces)
            if (w.Branch is not null) batch.BranchLinks.Add(new(Id, w.Branch, w.GitRoot ?? w.Folder, BranchRelation.StartedOn, Created));
        if (SubagentFolder is not null) batch.Worktrees.Add(new(SubagentFolder, SubagentBranch, null, root, Created, Id, "the subagent list of Antigravity"));
        if (SubagentBranch is not null) batch.BranchLinks.Add(new(Id, SubagentBranch, root, BranchRelation.Created, Created));
    }

    /// <summary>Changes when any stored value changes.</summary>
    public long Fingerprint() => IndexStore.Hash(string.Join('\n', [Title, IndexStore.Ms(Created), IndexStore.Ms(LastActive), Archived, IsSubagent, ParentId, SubagentBranch, SubagentFolder,
        .. Workspaces.Select(w => string.Join('\t', w.Folder, w.GitRoot, w.Branch, w.RemoteUrl))]));

    // ---------- reading ----------

    /// <summary>All rows of one summary database. A few milliseconds for some hundred conversations.</summary>
    public static List<ConversationSummary> ReadAll(string path) => ForeignDb.Read(path, db =>
    {
        var l = new List<ConversationSummary>();
        using var k = db.CreateCommand();
        k.CommandText = """
            SELECT conversation_id, title, preview, last_modified_time, workspace_uris, status, not_fully_idle, agent_name, parent_conversation_id, nesting_depth, raw_summary
            FROM conversation_summaries
            """;
        using var r = k.ExecuteReader();
        while (r.Read())
        {
            string? Text(int i) => r.IsDBNull(i) ? null : NullIfBlank(r.GetValue(i).ToString());
            if (Text(0) is not { } id) continue;
            var s = Decode(id, r.IsDBNull(10) ? default : r.GetFieldValue<byte[]>(10));
            bool sub = s.IsSubagent || Text(8) is not null || Text(9) is { } depth && depth != "0";
            l.Add(s with
            {
                Title = s.Title ?? Text(1) ?? (sub ? Text(7) : null) ?? FirstLine(Text(2)),
                Workspaces = s.Workspaces.Count > 0 ? s.Workspaces : ParseFolders(Text(4)),
                LastActive = ParseTime(Text(3)) ?? s.LastActive,
                IsSubagent = sub, ParentId = Text(8) ?? s.ParentId,
                Busy = Text(5) is { } status && status != "CASCADE_RUN_STATUS_IDLE" || Text(6) is { } active && active != "0"
            });
        }
        return l;
    });

    /// <summary>
    /// The command line and the app list each other's conversations, but partly without details.
    /// The row with details wins, then the newest.
    /// </summary>
    public static Dictionary<string, ConversationSummary> Merge(IEnumerable<ConversationSummary> rows)
    {
        var d = new Dictionary<string, ConversationSummary>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in rows)
            if (!d.TryGetValue(s.Id, out var o) || (s.HasDetails, s.LastActive ?? DateTimeOffset.MinValue).CompareTo((o.HasDetails, o.LastActive ?? DateTimeOffset.MinValue)) > 0) d[s.Id] = s;
        return d;
    }

    /// <summary>raw_summary: message CascadeTrajectorySummary.</summary>
    internal static ConversationSummary Decode(string id, ReadOnlySpan<byte> raw)
    {
        if (raw.IsEmpty) return new() { Id = id };
        var notes = Pb.Get(raw, 15);
        var s = DecodeTrajectory(id, Pb.Get(raw, 17));
        return s with
        {
            Title = NullIfBlank(Pb.Str(notes, 1)) ?? NullIfBlank(Pb.Str(raw, 1)) ?? s.Title,
            Workspaces = ReadWorkspaces(raw, 9) is { Count: > 0 } w ? w : s.Workspaces,
            Created = Pb.Time(Pb.Get(raw, 7)) ?? s.Created, LastActive = Pb.Time(Pb.Get(raw, 3)),
            Archived = Pb.Num(notes, 4) != 0, ForkParentId = NullIfBlank(Pb.Str(raw, 24)), HasDetails = true
        };
    }

    /// <summary>Message CortexTrajectoryMetadata. It is field 17 of the summary and also a row in every conversation database.</summary>
    internal static ConversationSummary DecodeTrajectory(string id, ReadOnlySpan<byte> own)
    {
        var agent = Pb.Get(own, 8);
        var parent = NullIfBlank(Pb.Str(own, 5));
        return new()
        {
            Id = id, Workspaces = ReadWorkspaces(own, 1), Created = Pb.Time(Pb.Get(own, 2)), ParentId = parent, IsSubagent = parent is not null || Pb.Num(own, 17) > 0,
            Title = NullIfBlank(Pb.Str(agent, 2)), SubagentBranch = NullIfBlank(Pb.Str(agent, 5)), SubagentFolder = NullIfBlank(PathNorm.Native(Pb.Str(agent, 6)))
        };
    }

    static List<Workspace> ReadWorkspaces(ReadOnlySpan<byte> message, int field)
    {
        var l = new List<Workspace>();
        var r = new Pb(message);
        while (r.Next())
        {
            if (r.Field != field || r.Wire != 2) continue;
            var folder = PathNorm.Native(Pb.Str(r.Bytes, 1));
            if (folder.Length == 0 || l.Any(x => x.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase))) continue;
            l.Add(new(folder, NullIfBlank(PathNorm.Native(Pb.Str(r.Bytes, 2))), NullIfBlank(Pb.Str(r.Bytes, 4)), WithoutLogin(NullIfBlank(Pb.Str(r.Bytes, 3, 2)))));
        }
        return l;
    }

    /// <summary>A remote url can hold a user name and a token. Neither may reach the index.</summary>
    internal static string? WithoutLogin(string? url)
    {
        int start = url?.IndexOf("://", StringComparison.Ordinal) ?? -1;
        if (url is null || start < 0) return url;
        start += 3;
        int end = url.IndexOf('/', start);
        int at = url.AsSpan(start, (end < 0 ? url.Length : end) - start).LastIndexOf('@');
        return at >= 0 ? url[..start] + url[(start + at + 1)..] : url;
    }

    static List<Workspace> ParseFolders(string? json)
    {
        if (json is null) return [];
        try
        {
            using var d = JsonDocument.Parse(json);
            if (d.RootElement.ValueKind != JsonValueKind.Array) return [];
            return [.. d.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => PathNorm.Native(e.GetString()))
                .Where(p => p.Length > 0).Select(p => new Workspace(p, null, null, null))];
        }
        catch (JsonException) { return []; }
    }

    /// <summary>"2026-01-31 08:47:35.2508407+00:00". The year 1 means that the time is not known.</summary>
    internal static DateTimeOffset? ParseTime(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) && t.Year > 1970 ? t : null;

    internal static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    internal static string? FirstLine(string? text)
    {
        if (NullIfBlank(text) is not { } t) return null;
        int n = t.AsSpan().IndexOfAny('\r', '\n');
        t = SecretText.Hide(n >= 0 ? t.AsSpan(0, n) : t);
        return t.Length <= 120 ? t : t[..119] + "…";
    }
}

/// <summary>Keeps the merged summaries in memory while the databases do not change.</summary>
sealed class SummaryCache(IReadOnlyList<AntigravityStore> stores)
{
    readonly Lock _lock = new();
    (FileStamp[] Stamps, Dictionary<string, ConversationSummary> Rows)? _cached;

    /// <summary>The rows and the state of the files from which they came. A database that cannot be read now has an empty stamp.</summary>
    public (FileStamp[] Stamps, Dictionary<string, ConversationSummary> Rows) Get()
    {
        lock (_lock)
        {
            var stamps = stores.Select(s => FileStamp.Of(s.SummaryDb)).ToArray();
            if (_cached is { } c && c.Stamps.AsSpan().SequenceEqual(stamps)) return c;
            var rows = new List<ConversationSummary>();
            bool all = true;
            for (int i = 0; i < stamps.Length; i++)
            {
                if (stamps[i] == default) continue;
                try { rows.AddRange(ConversationSummary.ReadAll(stores[i].SummaryDb)); }
                // Damaged, or a format of another version: there is nothing to gain before the file changes.
                catch (SqliteException e) when (e.SqliteErrorCode is 1 or 11 or 26) { }
                catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidCastException) { stamps[i] = default; all = false; }
            }
            var result = (stamps, ConversationSummary.Merge(rows));
            if (all) _cached = result;
            return result;
        }
    }
}
