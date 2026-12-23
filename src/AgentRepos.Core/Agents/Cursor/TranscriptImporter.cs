using System.Buffers;
using System.Text;
using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Cursor;

/// <param name="Slug">Name of the project folder. It comes from the path of the window, but the path cannot be read back from it.</param>
internal sealed record TranscriptFile(string Path, string Id, string? ParentId, string Slug, long Size, long WriteTicks)
{
    public DateTimeOffset Written => new(WriteTicks, TimeSpan.Zero);
    public bool IsCurrent(FileCursor? c) => c is not null && c.Size == Size && c.LastWriteUtcTicks == WriteTicks && TranscriptImporter.HasState(c);
}

/// <summary>A chat of the Cursor command line. Its database is not opened; "meta.json" has the folder and the times.</summary>
internal sealed record CliChat(string Id, string? Folder, string? Title, DateTimeOffset? Created, DateTimeOffset? Updated, FileCursor? MetaCursor);

/// <summary>Reads chats that only have a transcript: those of the command line, and those that Cursor's database lost.</summary>
internal sealed class TranscriptImporter(RepoFolders repos)
{
    const string Version = "1|";
    const int HeadBytes = 4096, TailBytes = 256, PartsPerLine = 1000;

    public const string CliNote = "Cursor's command line records no model, no token counts and no result of commands. Times are known only for your own messages.";
    public const string LostNote = "Read from a transcript. It has no model, no token counts and no result of commands.";

    public static bool HasState(FileCursor c) => c.State?.StartsWith(Version, StringComparison.Ordinal) == true;

    readonly record struct Part(string Type, string? Text, string? Name, int InputStart, int InputEnd);
    readonly record struct ShellCall(string Key, long Seq, string Name, ToolArgs Args);

    /// <param name="header">The row in Cursor's database, when the chat has one. Then title and times come from there.</param>
    public void Import(TranscriptFile file, FileCursor? cursor, CliChat? cli, ChatHeader? header, Func<string, string?> folderOfSlug, ImportBatch b)
    {
        using var s = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        long length = s.Length;
        var id = file.Id;
        long line = 0;
        DateTimeOffset? turn = null;
        bool described = false;
        var tally = new PathTally(repos);
        bool goOn = cursor is not null && HasState(cursor) && Restore(s, length, cursor);
        long offset = goOn ? cursor!.Offset : 0;
        // Also at the first read: the same chat can have been read from another project folder.
        if (!goOn) { b.ResetConversations.Add(id); line = 0; turn = null; described = false; tally = new PathTally(repos); }

        var folder = header?.Folder ?? cli?.Folder;
        var w = new ChatWriter(b, id, tally, folder, []);
        var shells = new List<ShellCall>();
        DateTimeOffset? firstTurn = null;
        var parts = new List<Part>();
        offset = ReadLines(s, offset, json => Line(json));
        EndTurn(file.Written);

        bool first = !described && w.Texts > 0;
        described |= first;
        folder ??= tally.BestRoot ?? folderOfSlug(file.Slug);
        var started = header?.Started ?? cli?.Created ?? (goOn ? null : PathTally.Min(firstTurn, PathTally.Min(File.GetCreationTimeUtc(file.Path), file.Written)));
        var last = header?.LastActive ?? PathTally.Max(cli?.Updated, file.Written);
        if (folder is not null) b.Paths.Add(new(id, folder, PathUse.WorkingFolder, started, last, goOn ? 0 : 1));
        b.Conversations.Add(new()
        {
            SourceId = id, Kind = file.ParentId is null ? ConversationKind.Main : ConversationKind.Subagent, ParentSourceId = file.ParentId,
            Title = header?.Title ?? cli?.Title ?? (first ? ChatWriter.TitleFrom(w.FirstUserText) : null), Folder = folder,
            StartedAt = started, LastActiveAt = last, SourcePath = file.Path,
            Tokens = first ? TokenCoverage.NotRecorded : null, Note = !first ? null : cli is not null ? CliNote : LostNote
        });
        tally.Flush(b, id);
        int head = (int)Math.Min(HeadBytes, offset);
        b.Cursors.Add(new(file.Path, Math.Max(file.Size, offset), offset, "", head, HashAt(s, 0, head), file.WriteTicks, WriteState(HashAt(s, Math.Max(0, offset - TailBytes), (int)Math.Min(TailBytes, offset)))));

        bool Restore(FileStream f, long size, FileCursor c)
        {
            if (size < c.Offset || HashAt(f, 0, c.HeadLength) != c.HeadHash) return false;
            try
            {
                using var d = JsonDocument.Parse(c.State.AsMemory(Version.Length));
                var e = d.RootElement;
                if (HashAt(f, Math.Max(0, c.Offset - TailBytes), (int)Math.Min(TailBytes, c.Offset)) != e.GetProperty("t").GetString()) return false;
                line = e.GetProperty("n").GetInt64();
                if (e.TryGetProperty("at", out var at)) turn = CursorJson.Time(at.GetInt64());
                described = e.TryGetProperty("d", out _);
                if (e.TryGetProperty("r", out var r)) foreach (var x in r.EnumerateObject()) tally.AddWeight(x.Name, x.Value.GetInt32());
                return true;
            }
            catch (Exception e) when (CursorJson.IsDamage(e) || e is KeyNotFoundException) { return false; }
        }

        string WriteState(string tail)
        {
            using var m = new MemoryStream();
            using (var j = new Utf8JsonWriter(m))
            {
                j.WriteStartObject();
                j.WriteString("t", tail); j.WriteNumber("n", line);
                if (turn is { } t) j.WriteNumber("at", t.ToUnixTimeMilliseconds());
                if (described) j.WriteBoolean("d", true);
                j.WriteStartObject("r"); foreach (var (k, v) in tally.TopRoots) j.WriteNumber(k, v); j.WriteEndObject();
                j.WriteEndObject();
            }
            return Version + Encoding.UTF8.GetString(m.GetBuffer().AsSpan(0, (int)m.Length));
        }

        // Commands have no time. They ran between the message of the user and the next one, or the end of the file.
        void EndTurn(DateTimeOffset? end)
        {
            foreach (var c in shells) w.Tool(c.Key, c.Seq, c.Name, ToolKind.Shell, c.Args, turn, turn is null || end < turn ? null : end, null, null, timed: false);
            shells.Clear();
        }

        bool Line(ReadOnlySpan<byte> json)
        {
            if (json.Trim(" \r\t"u8).IsEmpty) return true;
            parts.Clear();
            string? role;
            try { role = ReadLine(json, parts); }
            catch (Exception e) when (CursorJson.IsDamage(e)) { line++; return false; }
            long n = line++;
            for (int i = 0; i < parts.Count && i < PartsPerLine; i++)
            {
                var p = parts[i];
                string key = "t" + n + "." + i;
                long seq = n * PartsPerLine + i;
                if (p.Type == "text" && p.Text is not null)
                {
                    if (role == "user")
                    {
                        var at = HumanText.TimeOf(p.Text);
                        if (at is not null) { EndTurn(at); turn = at; firstTurn ??= at; }
                        if (HumanText.Clean(p.Text) is { } text) w.Text(key, seq, MessageRole.User, text, at);
                    }
                    else if (role == "assistant" && !string.IsNullOrWhiteSpace(p.Text)) w.Text(key, seq, MessageRole.Assistant, p.Text, null);
                }
                else if (p.Type == "tool_use")
                {
                    var (name, kind) = CursorTool.Describe(p.Name);
                    var a = new ToolArgs { WantPatch = kind == ToolKind.Edit };
                    if (p.InputEnd > p.InputStart) a.Read(json[p.InputStart..p.InputEnd]);
                    if (kind == ToolKind.Shell) shells.Add(new(key, seq, name, a));
                    else w.Tool(key, seq, name, kind, a, turn, null, null, null, timed: false);
                }
            }
            return true;
        }
    }

    static string? ReadLine(ReadOnlySpan<byte> json, List<Part> parts)
    {
        string? role = null;
        var r = new Utf8JsonReader(json);
        if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return null;
        while (CursorJson.NextProperty(ref r))
        {
            if (r.ValueTextEquals("role"u8)) { r.Read(); role = CursorJson.Text(ref r); r.Skip(); continue; }
            if (!r.ValueTextEquals("message"u8)) { r.Skip(); continue; }
            r.Read();
            if (r.TokenType != JsonTokenType.StartObject) { r.Skip(); continue; }
            while (CursorJson.NextProperty(ref r))
            {
                bool content = r.ValueTextEquals("content"u8);
                r.Read();
                if (content && r.TokenType == JsonTokenType.String) parts.Add(new("text", CursorJson.Text(ref r), null, 0, 0));
                else if (content && r.TokenType == JsonTokenType.StartArray)
                    while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                    {
                        if (r.TokenType == JsonTokenType.StartObject) parts.Add(ReadPart(ref r));
                        else r.Skip();
                    }
                else r.Skip();
            }
        }
        // The rest of the line must be complete too. A line that is being written is read again later.
        while (r.Read()) { }
        return role;
    }

    static Part ReadPart(ref Utf8JsonReader r)
    {
        string type = ""; string? text = null, name = null; int start = 0, end = 0;
        while (CursorJson.NextProperty(ref r))
        {
            if (r.ValueTextEquals("type"u8)) { r.Read(); type = CursorJson.Text(ref r) ?? ""; r.Skip(); }
            else if (r.ValueTextEquals("text"u8)) { r.Read(); text = CursorJson.Text(ref r); r.Skip(); }
            else if (r.ValueTextEquals("name"u8)) { r.Read(); name = CursorJson.Text(ref r); r.Skip(); }
            else if (r.ValueTextEquals("input"u8)) { r.Read(); start = (int)r.TokenStartIndex; r.Skip(); end = (int)r.BytesConsumed; }
            else r.Skip();
        }
        return new(type, text, name, start, end);
    }

    delegate bool LineAction(ReadOnlySpan<byte> line);

    /// <summary>Calls the action for each line from an offset. Returns the offset after the last complete line.</summary>
    static long ReadLines(FileStream s, long offset, LineAction action)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            s.Position = offset;
            int start = 0, end = 0;
            while (true)
            {
                int nl = buffer.AsSpan(start, end - start).IndexOf((byte)'\n');
                if (nl >= 0) { action(buffer.AsSpan(start, nl)); offset += nl + 1; start += nl + 1; continue; }
                if (start > 0) { buffer.AsSpan(start, end - start).CopyTo(buffer); end -= start; start = 0; }
                if (end == buffer.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, end).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                int n = s.Read(buffer, end, buffer.Length - end);
                if (n == 0) break;
                end += n;
            }
            // Some files have no line end after the last line. It counts only when it is complete.
            if (end > 0 && IsComplete(buffer.AsSpan(0, end)) && action(buffer.AsSpan(0, end))) offset += end;
            return offset;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    static bool IsComplete(ReadOnlySpan<byte> json)
    {
        try { var r = new Utf8JsonReader(json); while (r.Read()) { } return true; }
        catch (JsonException) { return false; }
    }

    static string HashAt(FileStream s, long offset, int length)
    {
        if (length <= 0) return CursorJson.Hash(default(ReadOnlySpan<byte>)).ToString("x16");
        var b = new byte[length];
        s.Position = offset;
        int n = s.ReadAtLeast(b, length, false);
        return CursorJson.Hash(b.AsSpan(0, n)).ToString("x16");
    }
}
