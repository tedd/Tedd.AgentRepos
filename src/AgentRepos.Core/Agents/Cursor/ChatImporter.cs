using System.Text;
using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Cursor;

/// <summary>What the index must remember about a chat to continue it later. Stored in <see cref="FileCursor.State"/>.</summary>
internal sealed class ChatState
{
    const string Version = "1";

    /// <summary>The database has the messages of this chat, so a transcript is not needed. The list of messages can still be empty.</summary>
    public bool HasMessages;
    /// <summary>Hash of the stored messages that Cursor's list does not have.</summary>
    public ulong Leftovers;
    /// <summary>The chat has text, and its title and note are written.</summary>
    public bool Described;
    /// <summary>Messages that were not complete when they were read, with a hash of their content then.</summary>
    public Dictionary<string, ulong> Open = [];
    public Dictionary<string, int> Roots = [];

    static string Prefix(ulong header) => $"{Version}|{header:x16}|";
    public static bool HasHeader(FileCursor? c, ulong header) => c?.State?.StartsWith(Prefix(header), StringComparison.Ordinal) == true;
    /// <summary>The same as <see cref="HasMessages"/> without parsing: it is always the first property.</summary>
    public static bool InDatabase(FileCursor? c) => c?.State is { Length: > 19 } s && s.StartsWith(Version + "|", StringComparison.Ordinal) && s.AsSpan(Version.Length + 18).StartsWith("{\"m\"");

    public string Write(ulong header)
    {
        using var m = new MemoryStream();
        using (var w = new Utf8JsonWriter(m))
        {
            w.WriteStartObject();
            if (HasMessages) w.WriteBoolean("m", true);
            if (Leftovers != 0) w.WriteNumber("l", Leftovers);
            if (Described) w.WriteBoolean("d", true);
            if (Open.Count > 0) { w.WriteStartObject("o"); foreach (var (k, v) in Open) w.WriteNumber(k, v); w.WriteEndObject(); }
            if (Roots.Count > 0) { w.WriteStartObject("r"); foreach (var (k, v) in Roots) w.WriteNumber(k, v); w.WriteEndObject(); }
            w.WriteEndObject();
        }
        return Prefix(header) + Encoding.UTF8.GetString(m.GetBuffer().AsSpan(0, (int)m.Length));
    }

    /// <summary>Null when there is no state, or when another version of this reader wrote it.</summary>
    public static ChatState? Parse(string? s)
    {
        if (s is null || !s.StartsWith(Version + "|", StringComparison.Ordinal) || s.Length < 19) return null;
        try
        {
            using var d = JsonDocument.Parse(s.AsMemory(Version.Length + 18));
            var r = new ChatState();
            foreach (var p in d.RootElement.EnumerateObject())
                switch (p.Name)
                {
                    case "m": r.HasMessages = p.Value.GetBoolean(); break;
                    case "l": r.Leftovers = p.Value.GetUInt64(); break;
                    case "d": r.Described = p.Value.GetBoolean(); break;
                    case "o": foreach (var x in p.Value.EnumerateObject()) r.Open[x.Name] = x.Value.GetUInt64(); break;
                    case "r": foreach (var x in p.Value.EnumerateObject()) r.Roots[x.Name] = x.Value.GetInt32(); break;
                }
            return r;
        }
        catch (Exception e) when (CursorJson.IsDamage(e)) { return null; }
    }
}

/// <summary>Reads one chat from Cursor's database. One instance per thread.</summary>
internal sealed class ChatImporter(RepoFolders repos, string dbPath, Func<DateTimeOffset> now)
{
    /// <summary>Space between two listed messages. A message that the list does not have goes between them, by its milliseconds.</summary>
    const long Step = 100_000_000_000;
    static readonly TimeSpan LongestGuess = TimeSpan.FromMinutes(10);
    readonly CursorBubble _bubble = new();

    public static string CursorPath(string dbPath, string id) => dbPath + "#" + id;

    /// <returns>True when the database has the messages. Else a transcript can have them.</returns>
    public bool Import(CursorDb db, ChatHeader h, FileCursor? cursor, bool transcriptRead, ImportBatch b)
    {
        var order = db.ChunkedOrder(h.Id);
        bool inline = order.Count == 0;
        var detail = db.Detail(h.Id);
        if (inline) order = detail.Order;
        var listed = new HashSet<string>(order.Count);
        order.RemoveAll(o => !listed.Add(o.Id));
        // The newer format keeps copies of old messages, which repeat the listed ones. In the older format
        // the rest has messages that are nowhere else, for example of a turn that was undone.
        var rest = inline ? db.BubbleIds(h.Id) : [];
        rest.RemoveAll(listed.Contains);
        ulong restHash = 0;
        foreach (var r in rest) restHash += CursorJson.Hash(r);

        var saved = ChatState.Parse(cursor?.State);
        bool goOn = saved is { HasMessages: true } && cursor!.Offset <= order.Count && saved.Leftovers == restHash && cursor.HeadHash == HashOf(order, (int)cursor.Offset);
        int from = goOn ? (int)cursor!.Offset : 0;
        bool sameHeader = ChatState.HasHeader(cursor, h.Hash);
        if (goOn && from == order.Count && sameHeader && saved!.Open.All(o => HashOfValue(o.Key) == o.Value)) return true;
        var state = new ChatState { Leftovers = restHash, Described = goOn && saved!.Described };

        var fallback = h.Repos.Select(r => PathNorm.Native(r.Path)).Where(p => p.Length > 0).ToList();
        if (h.WorkspaceFile is not null) fallback.AddRange(repos.WorkspaceFolders(h.WorkspaceFile));
        var tally = new PathTally(repos);
        if (goOn) foreach (var (k, v) in saved!.Roots) tally.AddWeight(k, v);
        else foreach (var r in h.Repos) tally.Weigh(r.Path, PathTally.ShellWeight, false, fallback);
        var w = new ChatWriter(b, h.Id, tally, h.Folder, fallback);

        string? model = null;
        int found = 0, extra = 0;
        bool tokens = false;
        var times = new DateTimeOffset?[order.Count];
        HashSet<ulong>? seen = rest.Count > 0 && !goOn ? [] : null;
        Func<string, string?> resolve = Resolver(detail.Files);
        var recent = now().AddDays(-1);
        ulong hash = 0;

        if (goOn && saved!.Open.Count > 0)
            for (int i = 0; i < from; i++) if (saved.Open.ContainsKey(order[i].Id)) Listed(i);
        for (int i = from; i < order.Count; i++) Listed(i);
        if (!goOn) foreach (var id in rest) Unlisted(id);
        if (!goOn)
            foreach (var f in detail.Files)
                if (PathNorm.Key(f).Length > 0 && !tally.Has(PathUse.Edit, f)) w.Edit(f, null);

        bool has = state.HasMessages = goOn || found > 0;
        // Without messages the chat has no cursor that protects the counted paths, so they are not written. Often this is a new, empty chat.
        if (!has && sameHeader) return false;
        if (!goOn && has && (cursor is not null || transcriptRead)) b.ResetConversations.Add(h.Id);
        Describe();
        return has;

        void Listed(int i)
        {
            var o = order[i];
            times[i] = o.At;
            if (o.Capability == CursorBubble.Thinking || o.Simulated) return;
            if (!Load(o.Id))
            {
                // Not written yet, or written in part.
                if ((o.At ?? h.LastActive) > recent) state.Open[o.Id] = hash;
                return;
            }
            var x = _bubble;
            var at = times[i] = x.At ?? o.At;
            found++;
            if (x.IsTool)
            {
                bool open = x.IsOpen && at > recent;
                if (open) state.Open[o.Id] = hash;
                Tool(o.Id, (i + 1) * Step, at, x.Ended ?? (x.Kind == ToolKind.Shell ? EndOf(i, at) : null), open);
            }
            else
            {
                Text(o.Id, (i + 1) * Step, at);
                // The answer can still grow while it is the last message.
                if (i == order.Count - 1 && x.Type == CursorBubble.Assistant && at > recent) state.Open[o.Id] = hash;
            }
        }

        void Unlisted(string id)
        {
            if (!Load(id) || _bubble.Capability == CursorBubble.Thinking) return;
            var x = _bubble;
            if (!x.IsTool && string.IsNullOrWhiteSpace(x.Text) || x.Simulated) return;
            if (!seen!.Add(Fingerprint(x))) return;
            found++; extra++;
            long seq = Place(times, x.At, h.CreatedAt);
            if (x.IsTool) Tool(id, seq, x.At, x.Ended, false); else Text(id, seq, x.At);
        }

        bool Load(string id)
        {
            bool ok = false;
            hash = 0;
            db.Value("bubbleId:" + h.Id + ":" + id, v => { ok = _bubble.Read(v); if (_bubble.At is null || _bubble.At > recent) hash = CursorJson.Hash(v); });
            return ok;
        }

        ulong HashOfValue(string id)
        {
            ulong x = 0;
            db.Value("bubbleId:" + h.Id + ":" + id, v => x = CursorJson.Hash(v));
            return x;
        }

        void Tool(string id, long seq, DateTimeOffset? at, DateTimeOffset? ended, bool open)
        {
            var x = _bubble;
            seen?.Add(Fingerprint(x));
            w.Tool(id, seq, x.Tool, x.Kind, x.Args, at, ended, x.Succeeded, x.Output, open, resolve);
        }

        void Text(string id, long seq, DateTimeOffset? at)
        {
            var x = _bubble;
            if (x.Type == CursorBubble.User && x.Model is { Length: > 0 } and not "default") model = x.Model;
            if (x.Input > 0 || x.OutputTokens > 0)
            {
                tokens = true;
                b.Usage.Add(new(id, h.Id, Known(x.Model) ?? model ?? detail.Model, at, x.Input, 0, 0, x.OutputTokens, h.CreatedAt));
            }
            if (x.Simulated || x.Capability != 0 || string.IsNullOrWhiteSpace(x.Text)) return;
            seen?.Add(Fingerprint(x));
            bool user = x.Type == CursorBubble.User;
            w.Text(id, seq, user ? MessageRole.User : MessageRole.Assistant, x.Text, at);
        }

        // Older versions record only the start. The next message that is not a tool call follows after the result.
        DateTimeOffset? EndOf(int i, DateTimeOffset? start)
        {
            for (int k = i + 1; k < order.Count && start is not null; k++)
                if (order[k].Capability != CursorBubble.ToolCall && order[k].At is { } t && t >= start) return t - start <= LongestGuess ? t : null;
            return null;
        }

        void Describe()
        {
            bool first = !state.Described && w.Texts > 0;
            state.Described |= first;
            foreach (var (k, v) in tally.TopRoots) state.Roots[k] = v;
            if (has && h.Folder is not null) b.Paths.Add(new(h.Id, h.Folder, PathUse.WorkingFolder, h.Started, h.LastActive, goOn ? 0 : 1));
            var workspace = h.WorkspaceFile is null ? [] : repos.WorkspaceFolders(h.WorkspaceFile);
            b.Conversations.Add(new()
            {
                SourceId = h.Id, Kind = h.Subagent ? ConversationKind.Subagent : ConversationKind.Main, ParentSourceId = h.Subagent ? h.ParentId : null,
                Title = h.Title ?? (first ? ChatWriter.TitleFrom(w.FirstUserText) : null), Model = model ?? Known(detail.Model) ?? (goOn ? null : detail.Model),
                Folder = h.Folder ?? tally.BestRoot ?? (workspace.Count == 1 ? workspace[0] : null), Branch = h.DisplayBranch,
                StartedAt = h.Started, LastActiveAt = PathTally.Max(h.LastActive, w.Last), Archived = h.Archived, SourcePath = has ? dbPath : null,
                Tokens = tokens ? TokenCoverage.Partial : first ? TokenCoverage.NotRecorded : null,
                // A chat with a note is visible in the app. Drafts without text must stay hidden, so they get none.
                Note = first ? NoteFor(h, tokens, extra) : null
            });
            b.BranchLinks.AddRange(h.Links());
            if (has) tally.Flush(b, h.Id);
            int read = has ? order.Count : 0;
            b.Cursors.Add(new(CursorPath(dbPath, h.Id), h.Recency, read, "", read, HashOf(order, read), 0, state.Write(h.Hash)));
        }
    }

    static readonly DateTimeOffset LastTokens = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);

    static string NoteFor(ChatHeader h, bool tokens, int extra)
    {
        var s = tokens ? "Token counts are partial: Cursor recorded one reading per turn, and none since January 2026."
            : h.Started >= LastTokens ? "Cursor does not record token counts since January 2026." : "Cursor recorded no token counts for this conversation.";
        return extra == 0 ? s : s + $" {extra} messages are not in Cursor's own list, for example because a turn was undone. They are shown by time.";
    }

    static string? Known(string? model) => model is null or "" or "default" ? null : model;

    static string HashOf(List<BubbleRef> order, int count)
    {
        ulong h = CursorJson.Hash("");
        for (int i = 0; i < count; i++) h = CursorJson.Hash(order[i].Id, h);
        return h.ToString("x16");
    }

    static ulong Fingerprint(CursorBubble x) => x.IsTool
        ? CursorJson.Hash(CursorTool.Line(x.Tool, x.Kind, x.Args), CursorJson.Hash(x.ToolCallId ?? ""))
        : CursorJson.Hash(x.Text?.Trim() ?? "", (ulong)x.Type);

    /// <summary>After the last listed message that is not newer.</summary>
    static long Place(DateTimeOffset?[] times, DateTimeOffset? at, long created)
    {
        if (at is null) return (times.Length + 1) * Step - 1;
        for (int i = times.Length - 1; i >= 0; i--)
            if (times[i] is { } t && t <= at) return (i + 1) * Step + Math.Clamp((long)(at.Value - t).TotalMilliseconds, 0, Step - 2) + 1;
        return Math.Clamp(at.Value.ToUnixTimeMilliseconds() - created, 0, Step - 2) + 1;
    }

    /// <summary>A window with several folders gives relative paths without the folder. Cursor's list of changed files has the full path.</summary>
    static Func<string, string?> Resolver(List<string> files)
    {
        List<(string Key, string File)>? all = null;
        return relative =>
        {
            all ??= [.. files.Select(f => (Key: PathNorm.Key(f), File: f)).Where(f => f.Key.Length > 0).DistinctBy(f => f.Key)];
            var end = "/" + relative.Replace((char)92, '/').TrimStart('.', '/').ToLowerInvariant();
            var hits = all.Where(f => f.Key.EndsWith(end, StringComparison.Ordinal)).Take(2).ToList();
            return hits.Count == 1 ? hits[0].File : null;
        };
    }
}
