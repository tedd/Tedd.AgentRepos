using System.Text;
using System.Text.Json;
using AgentRepos.Core.Model;
using Microsoft.Win32.SafeHandles;

namespace AgentRepos.Core.Agents.Claude;

/// <param name="Cursor">The valid cursor of this conversation. Its path is another one when the file was moved.</param>
sealed record TranscriptWork(TranscriptFile File, FileCursor? Cursor);

/// <summary>
/// Turns transcripts into index records. One instance per thread; it collects several files in one batch.
/// A batch can end in the middle of a file: the cursor then has the position after the last line and the state of the reader.
/// </summary>
sealed class TranscriptReader(IAgentIndex index, DesktopIndex desktop, QuotaTracker quota, CancellationToken ct)
{
    /// <summary>The first batches are small, so that the user sees the newest conversations soon. Larger ones cost less in total.</summary>
    const int FirstBatches = 3, FirstRecords = 3000, FirstMs = 1000, BatchRecords = 10_000, BatchMs = 5000, BatchChars = 6_000_000, MaxText = 200_000;
    const string Synthetic = "<synthetic>";

    enum CallKind : byte { Shell, Edit, Script, Question }
    sealed record Call(long Offset, CallKind Kind, string? Text, string? Cwd, long Start, bool IsVirtual, string? Parent, bool InBackground);
    sealed class Span { public long First, Last; public int Count; }

    readonly TranscriptParser _parser = new();
    readonly List<(int Index, string? Model, TokenCount Usage)> _advisor = [];

    ImportBatch _batch = new();
    int _chars, _commits;
    long _batchStart = Environment.TickCount64;
    readonly List<(string Type, long Reset, long At)> _rejected = [];

    // The file that is read now
    TranscriptFile _file = null!;
    SafeFileHandle _handle = null!;
    FileCursor? _old;
    TranscriptState _s = new();
    long _length, _at, _rank;
    string _fileId = "";
    bool _reset, _dirty, _restoring;
    string? _lastCwd;
    readonly Dictionary<string, Call> _pending = [];
    readonly Dictionary<string, CallTime> _scripts = [], _inner = [];
    readonly Dictionary<(string Path, PathUse Use), Span> _paths = [];
    readonly Dictionary<string, UsageUpsert> _usage = [];
    readonly HashSet<string> _edits = [], _worktrees = [];

    public long Lines { get; private set; }
    public long BadLines { get; private set; }
    public long Bytes { get; private set; }

    /// <summary>Reads the new part of one file. A file that cannot be opened now is left for the next sync.</summary>
    public void Read(TranscriptWork work)
    {
        try
        {
            using var h = File.OpenHandle(work.File.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
            Begin(work, h, RandomAccess.GetLength(h));
            long from = _at;
            try
            {
                JsonLines.Read(h, _at, _length, OnLine, ct);
                EndPart(true);
            }
            // The records up to the last line are in the batch, so their position must be stored too.
            catch (IOException) { EndPart(false); }
            Bytes += _at - from;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        CommitWhenFull();
    }

    void Begin(TranscriptWork work, SafeFileHandle h, long length)
    {
        _file = work.File; _handle = h; _old = work.Cursor; _length = length; _fileId = FileIdentity.Id(h);
        _rank = _file.CreatedMs;
        _pending.Clear(); _scripts.Clear(); _inner.Clear(); _paths.Clear(); _usage.Clear(); _edits.Clear(); _worktrees.Clear();
        _dirty = _reset = false; _lastCwd = null; _at = 0;
        _s = new();
        if (_old is null) return;
        if (_old.FileId == _fileId && length >= _old.Offset && FileIdentity.HeadHash(h, _old.HeadLength) == _old.HeadHash && ClaudeJson.Parse(_old.State, ClaudeJson.Default.TranscriptState) is { } s)
        {
            _s = s; _at = _old.Offset;
            foreach (var c in s.Scripts ?? []) _scripts[c.Id] = c;
            foreach (var c in s.Inner ?? []) _inner[c.Id] = c;
            if (_at < length) Restore(h, s.Pending ?? []);
        }
        else _reset = true;
    }

    /// <summary>Reads the open tool calls again from their stored positions.</summary>
    void Restore(SafeFileHandle h, List<long> offsets)
    {
        _restoring = true;
        try
        {
            foreach (var o in offsets)
                if (o >= 0 && o < _at) JsonLines.Read(h, o, _at, (start, line) =>
                {
                    if (_parser.TryParse(line, _file.SessionId, out var r) && r.Type == LineType.Assistant) Guarded(start, line, in r);
                    return false;
                }, ct);
        }
        finally { _restoring = false; }
    }

    bool OnLine(long start, ReadOnlySpan<byte> line)
    {
        Lines++;
        if (_parser.TryParse(line, _file.SessionId, out var r)) { if (r.Type != LineType.Other) Guarded(start, line, in r); }
        else BadLines++;
        _at = start + line.Length + 1;
        if (IsFull) { EndPart(false); Commit(); }
        return true;
    }

    void Guarded(long start, ReadOnlySpan<byte> line, in TranscriptLine r)
    {
        try { Apply(start, line, in r); }
        catch (Exception e) when (Json.IsDamage(e)) { BadLines++; }
    }

    void Apply(long start, ReadOnlySpan<byte> line, in TranscriptLine r)
    {
        switch (r.Type)
        {
            case LineType.User or LineType.Assistant:
                if (!_restoring) Common(in r);
                if (r.Type == LineType.User) User(start, line, in r); else Assistant(start, line, in r);
                break;
            case LineType.HostRow: Inner(in r); break;
            case LineType.CustomTitle: Title(r.Value, 3); break;
            case LineType.AiTitle: Title(r.Value, 2); break;
            case LineType.AgentName: Title(r.Value, 1); break;
            case LineType.Relocated: if (r.Value is { Length: > 0 }) { _s.Folder = r.Value; _dirty = true; } break;
            case LineType.PrLink:
                if (r.Url is { Length: > 0 }) { _batch.PullRequests.Add(new(_file.SourceId, r.Url, r.Number, r.Repository, null, null, Time(r.At))); _dirty = true; }
                break;
            case LineType.WorktreeState: EnteredWorktree(line, r.Worktree); break;
        }
    }

    void Title(string? title, int rank)
    {
        if (string.IsNullOrWhiteSpace(title) || rank < _s.TitleRank) return;
        title = ClaudeText.Redact(title.Trim());
        if (title == _s.Title) return;
        _s.Title = title; _s.TitleRank = rank; _dirty = true;
    }

    /// <summary>Times, folder and branch of a conversation line.</summary>
    void Common(in TranscriptLine r)
    {
        _dirty = true;
        if (r.At > 0) { if (_s.First == 0) _s.First = r.At; _s.Last = Math.Max(_s.Last, r.At); }
        if (r.IsVirtual || r.Cwd is not { Length: > 0 } cwd) return;
        Touch(cwd, PathUse.WorkingFolder, r.At);
        bool first = _s.Folder is null;
        _s.Folder ??= cwd;
        if (!_file.IsMain) { if (!ReferenceEquals(cwd, _lastCwd)) OwnWorktree(cwd); }
        // The recorded branch does not follow the folder of the line. It is right for the first folder only.
        else if (r.GitBranch is { Length: > 0 } b && b != "HEAD" && b != _s.LastBranch && (first || cwd == _s.Folder))
        {
            _batch.BranchLinks.Add(new(_file.SourceId, b, cwd, _s.StartBranch is null ? BranchRelation.StartedOn : BranchRelation.Interacted, Time(r.At)));
            _s.StartBranch ??= b;
            _s.LastBranch = b;
        }
        _lastCwd = cwd;
    }

    void Touch(string path, PathUse use, long at)
    {
        if (!_paths.TryGetValue((path, use), out var s)) _paths[(path, use)] = s = new() { First = at, Last = at };
        s.Count++;
        if (at <= 0) return;
        if (s.First <= 0 || at < s.First) s.First = at;
        if (at > s.Last) s.Last = at;
    }

    /// <summary>
    /// Claude Code makes a worktree for an isolated agent: ".claude/worktrees/agent-(start of the agent id)" or ".../(workflow run)-(number)",
    /// with the branch "worktree-(folder name)". The folder name proves the owner.
    /// </summary>
    void OwnWorktree(string cwd)
    {
        var p = PathNorm.Native(cwd).Split('\\');
        for (int i = 1; i < p.Length; i++)
        {
            bool own = p[i].Length >= 14 && p[i].StartsWith("agent-", StringComparison.Ordinal) && _file.SourceId.StartsWith(p[i], StringComparison.Ordinal)
                || _file.RunId is { } run && p[i].Length > run.Length + 1 && p[i].StartsWith(run + "-", StringComparison.Ordinal) && p[i].AsSpan(run.Length + 1).IndexOfAnyExceptInRange('0', '9') < 0;
            if (!own) continue;
            if (!_worktrees.Add(p[i])) return;
            var repo = i > 2 && p[i - 1] == "worktrees" && p[i - 2] == ".claude" ? string.Join('\\', p[..(i - 2)]) : null;
            _batch.Worktrees.Add(new(string.Join('\\', p[..(i + 1)]), "worktree-" + p[i], null, repo, Time(_s.First), _file.SourceId, "the agent records of Claude Code"));
            return;
        }
    }

    void EnteredWorktree(ReadOnlySpan<byte> line, Slice session)
    {
        if (session.IsEmpty) return;
        var j = new Utf8JsonReader(session.Of(line));
        if (!j.Read() || j.TokenType != JsonTokenType.StartObject) return;
        string? path = null, branch = null, original = null; bool existing = false;
        while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
            if (j.ValueTextEquals("worktreePath"u8)) path = Json.String(ref j);
            else if (j.ValueTextEquals("worktreeBranch"u8)) branch = Json.String(ref j);
            else if (j.ValueTextEquals("originalCwd"u8)) original = Json.String(ref j);
            else if (j.ValueTextEquals("enteredExisting"u8)) existing = Json.Bool(ref j);
            else { j.Read(); j.Skip(); }
        // The record is repeated often.
        if (string.IsNullOrEmpty(path) || !_worktrees.Add(path + "|" + branch)) return;
        _dirty = true;
        if (!existing) _batch.Worktrees.Add(new(path, branch, null, original, null, _file.SourceId, "the session records of Claude Code"));
        if (!string.IsNullOrEmpty(branch)) _batch.BranchLinks.Add(new(_file.SourceId, branch, original ?? path, existing ? BranchRelation.Interacted : BranchRelation.Created, null));
    }

    // ---------- user lines ----------

    void User(long start, ReadOnlySpan<byte> line, in TranscriptLine r)
    {
        var blocks = _parser.Blocks;
        bool result = false;
        for (int i = 0; i < blocks.Count; i++) if (blocks[i].Type == BlockType.ToolResult) { result = true; Result(start + i, line, in r, blocks[i]); }
        if (result || r.IsVirtual) return;
        if (r.IsCompactSummary) { Message(in r, start, 0, MessageRole.Notice, "Earlier messages were summarized to save space"); return; }
        if (r.IsMeta || r.Origin is not (null or "human")) return;

        var sb = new StringBuilder(); MessageRole? role = null;
        foreach (var b in blocks)
        {
            string? t = null;
            if (b.Type == BlockType.Image) t = "[image]";
            else if (b.Type == BlockType.Text && Json.Text(line, b.Text) is { } raw && ClaudeText.FromUser(raw) is { } u) { t = u.Text; role = role == MessageRole.User ? role : u.Role; }
            if (string.IsNullOrEmpty(t)) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(t);
        }
        if (sb.Length == 0) return;
        var text = sb.ToString();
        if (!_file.IsMain && r.Origin is null)
        {
            // The first message of an agent is its task, written by the agent that started it. The others are notes of the program.
            if (_s.HasTask) return;
            _s.HasTask = true;
            if (_s.TitleRank == 0) _s.Title ??= ClaudeText.TitleFrom(text);
            Message(in r, start, 0, MessageRole.Notice, "Task: " + (text.Length > 2000 ? text[..2000] + "…" : text));
            return;
        }
        role ??= MessageRole.User;
        if (role == MessageRole.User && _s.Title is null) _s.Title = ClaudeText.TitleFrom(text);
        Message(in r, start, 0, role.Value, text);
    }

    void Message(in TranscriptLine r, long seq, int block, MessageRole role, string text)
    {
        if (_restoring || string.IsNullOrWhiteSpace(text)) return;
        if (role != MessageRole.Tool) text = ClaudeText.Redact(text); // a tool line is redacted before it is shortened
        if (text.Length > MaxText) text = text[..MaxText];
        var key = r.Uuid ?? "@" + seq;
        _batch.Messages.Add(new(_file.SourceId, block == 0 ? key : key + "#" + block, seq, role, text, Time(r.At)));
        _chars += text.Length;
    }

    // ---------- assistant lines ----------

    void Assistant(long start, ReadOnlySpan<byte> line, in TranscriptLine r)
    {
        bool real = !r.IsVirtual && r.Model is not (null or Synthetic);
        if (real && !_restoring)
        {
            _s.Model = r.Model;
            if (r.HasUsage && r.MessageId is { Length: > 0 } message)
            {
                _s.HasUsage = true;
                Usage(message, r.Model, in r, r.Usage);
                TranscriptParser.AdvisorCalls(line, r.Iterations, _advisor);
                foreach (var a in _advisor) Usage(message + "#" + a.Index, a.Model, in r, a.Usage);
            }
        }
        if (!r.Quota.IsEmpty && !_restoring) Rejected(line, r.Quota, r.At);
        for (int i = 0; i < _parser.Blocks.Count; i++)
        {
            var b = _parser.Blocks[i];
            if (b.Type == BlockType.Text)
            {
                if (r.IsVirtual || Json.Text(line, b.Text) is not { } text) continue;
                Message(in r, start + i, i, r.IsApiError ? MessageRole.Notice : MessageRole.Assistant, r.IsApiError && text.Length > 300 ? text[..300] + "…" : text);
            }
            else if (b.Type == BlockType.ToolUse && b.Name is { Length: > 0 }) ToolCall(start, i, line, in r, b);
        }
    }

    void Usage(string key, string? model, in TranscriptLine r, TokenCount t)
    {
        // A copy of a conversation has the same message ids. The one with its own session id, else the oldest file, owns them.
        long rank = _rank + (r.IsOwn ? 0 : 1L << 62);
        if (_usage.TryGetValue(key, out var o))
            _usage[key] = o with
            {
                Input = Math.Max(o.Input, t.Input), CacheWrite = Math.Max(o.CacheWrite, t.CacheWrite), CacheRead = Math.Max(o.CacheRead, t.CacheRead), Output = Math.Max(o.Output, t.Output),
                OwnerRank = Math.Min(o.OwnerRank, rank)
            };
        else _usage[key] = new(key, _file.SourceId, model, Time(r.At), t.Input, t.CacheWrite, t.CacheRead, t.Output, rank);
    }

    void Rejected(ReadOnlySpan<byte> line, Slice limits, long at)
    {
        var j = new Utf8JsonReader(limits.Of(line));
        if (!j.Read() || j.TokenType != JsonTokenType.StartObject) return;
        string? status = null, type = null; long reset = 0;
        while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
            if (j.ValueTextEquals("status"u8)) status = Json.String(ref j);
            else if (j.ValueTextEquals("rateLimitType"u8)) type = Json.String(ref j);
            else if (j.ValueTextEquals("resetsAt"u8)) reset = Json.Long(ref j);
            else { j.Read(); j.Skip(); }
        if (status == "rejected" && type is not null && at > 0 && reset is > 1_500_000_000 and < 5_000_000_000) _rejected.Add((type, reset, at));
    }

    // ---------- tools ----------

    void ToolCall(long start, int block, ReadOnlySpan<byte> line, in TranscriptLine r, in ContentBlock b)
    {
        Message(in r, start + block, block, MessageRole.Tool, _restoring ? "" : ClaudeText.ToolLine(b.Name!, line, b.Input));
        if (b.Id is not { Length: > 0 } id) return;
        CallKind? kind = b.Name switch
        {
            "Bash" or "PowerShell" or "bash" => CallKind.Shell,
            "Edit" or "Write" or "MultiEdit" or "NotebookEdit" => CallKind.Edit,
            "REPL" => CallKind.Script,
            "AskUserQuestion" => CallKind.Question,
            _ => null
        };
        if (kind is null) return;
        string? text = null; bool background = false;
        if (kind is CallKind.Shell or CallKind.Edit && !b.Input.IsEmpty)
        {
            var j = new Utf8JsonReader(b.Input.Of(line));
            if (j.Read() && j.TokenType == JsonTokenType.StartObject)
                while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
                    if (j.ValueTextEquals("command"u8) || j.ValueTextEquals("file_path"u8) || j.ValueTextEquals("notebook_path"u8)) text = Json.String(ref j) ?? text;
                    else if (j.ValueTextEquals("run_in_background"u8)) background = Json.Bool(ref j);
                    else { j.Read(); j.Skip(); }
            if (string.IsNullOrEmpty(text)) return;
        }
        _pending[id] = new(start, kind.Value, text, r.Cwd, r.At, r.IsVirtual, r.RanBy, background);
        if (kind == CallKind.Script) _scripts[id] = new(id, r.At, 0);
    }

    /// <summary>
    /// A call inside a script (REPL). The lines of such calls are written after the script and all have the time of that moment.
    /// The "host-row" records are written while the script runs, so they have the true time.
    /// </summary>
    void Inner(in TranscriptLine r)
    {
        var b = r.Block;
        if (b.Id is not { Length: > 0 } id || r.At <= 0) return;
        if (_inner.Count > 2000) _inner.Clear();
        if (b.Type == BlockType.ToolUse) _inner.TryAdd(id, new(id, r.At, 0));
        else if (b.Type == BlockType.ToolResult && _inner.TryGetValue(id, out var c)) _inner[id] = c with { End = r.At };
    }

    /// <summary>When the call ran. Without own times, the time of the script around it.</summary>
    (long Start, long End) TimesOf(string id, Call c, long resultAt)
    {
        if (!c.IsVirtual) return (c.Start, resultAt);
        if (_inner.Remove(id, out var own)) return (own.Start, own.End > 0 ? own.End : resultAt);
        CallTime? script = null;
        if (c.Parent is not null) _scripts.TryGetValue(c.Parent, out script);
        else foreach (var s in _scripts.Values) if (s.Start <= c.Start && (script is null || s.Start >= script.Start)) script = s;
        if (script is null) return (c.Start, resultAt);
        return (Math.Min(script.Start, c.Start), script.End > 0 && script.End < resultAt ? script.End : resultAt);
    }

    void Result(long seq, ReadOnlySpan<byte> line, in TranscriptLine r, in ContentBlock b)
    {
        if (b.Id is not { Length: > 0 } id) return;
        if (!_pending.Remove(id, out var c)) { _inner.Remove(id); return; }
        var (start, end) = TimesOf(id, c, r.At);
        switch (c.Kind)
        {
            case CallKind.Script:
                if (_scripts.TryGetValue(id, out var s)) _scripts[id] = s with { End = r.At };
                // Inner calls refer to one of the last scripts only.
                if (_scripts.Count > 32) foreach (var old in _scripts.Values.OrderBy(x => x.Start).Take(_scripts.Count - 16).ToList()) _scripts.Remove(old.Id);
                break;
            case CallKind.Edit:
                // Copied history can hold the same call twice.
                if (!b.IsError && _edits.Add(id) && Absolute(c.Cwd, c.Text!) is { } path) Touch(path, PathUse.Edit, start);
                break;
            case CallKind.Question: Answers(seq, line, in r); break;
            case CallKind.Shell: Shell(id, c, start, end, line, in r, b); break;
        }
    }

    static string? Absolute(string? cwd, string path) =>
        PathNorm.Key(path).Length > 0 ? path : PathNorm.Key(cwd).Length > 0 && !Path.IsPathRooted(path) ? cwd + "/" + path : null;

    /// <summary>What the person chose or wrote in a question dialog.</summary>
    void Answers(long seq, ReadOnlySpan<byte> line, in TranscriptLine r)
    {
        if (r.ToolUseResult.IsEmpty) return;
        var j = new Utf8JsonReader(r.ToolUseResult.Of(line));
        if (!j.Read() || j.TokenType != JsonTokenType.StartObject) return;
        var sb = new StringBuilder();
        while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
        {
            bool answers = j.ValueTextEquals("answers"u8);
            j.Read();
            if (!answers || j.TokenType != JsonTokenType.StartObject) { j.Skip(); continue; }
            while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
            {
                var question = j.GetString();
                j.Read();
                var list = new List<string>();
                if (j.TokenType == JsonTokenType.String) list.Add(j.GetString()!);
                else if (j.TokenType == JsonTokenType.StartArray) { while (j.Read() && j.TokenType != JsonTokenType.EndArray) if (j.TokenType == JsonTokenType.String) list.Add(j.GetString()!); else j.Skip(); }
                else j.Skip();
                if (list.Count > 0) sb.Append(sb.Length > 0 ? "\n" : "").Append(question).Append(' ').AppendJoin(", ", list);
            }
        }
        if (sb.Length > 0) Message(in r, seq, 0, MessageRole.User, sb.ToString());
    }

    void Shell(string id, Call c, long start, long end, ReadOnlySpan<byte> line, in TranscriptLine r, in ContentBlock b)
    {
        bool proof = !b.Content.IsEmpty && HasGitProof(b.Content.Of(line));
        if (!proof && !GitCommandParser.MayContain(c.Text!)) return;
        // The result of a background call only says that it started.
        DateTimeOffset? ended = c.InBackground ? null : Time(end);
        AddGit(id, c, start, ended, c.InBackground ? null : !b.IsError, proof ? Json.TextOrBlocks(line, b.Content) : null, out int firstAction, out int firstCommit);
        if (!r.ToolUseResult.IsEmpty && r.ToolUseResult.Of(line).IndexOf("\"gitOperation\""u8) >= 0) GitOperation(line, r.ToolUseResult, c, ended ?? Time(start), firstAction, firstCommit);
    }

    void AddGit(string id, Call c, long start, DateTimeOffset? ended, bool? succeeded, string? output, out int firstAction, out int firstCommit)
    {
        firstAction = _batch.GitActions.Count; firstCommit = _batch.Commits.Count;
        GitFacts.Add(_batch, _file.SourceId, id, c.Text!, c.Cwd, Time(start), ended, succeeded, output);
        for (int i = firstAction; i < _batch.GitActions.Count; i++) _batch.GitActions[i] = _batch.GitActions[i] with { Command = ClaudeText.Redact(_batch.GitActions[i].Command) };
    }

    /// <summary>A quick search in the raw JSON for the lines that <see cref="GitOutputParser"/> knows. Tool output is large and nearly never has them.</summary>
    internal static bool HasGitProof(ReadOnlySpan<byte> s)
    {
        if (s.IndexOf("Preparing worktree ("u8) >= 0 || s.IndexOf("Switched to a new branch '"u8) >= 0) return true;
        for (int from = 0; s[from..].IndexOf("] "u8) is var i and >= 0; from += i + 2)
        {
            int e = from + i, k = e;
            while (k > 0 && s[k - 1] is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f') k--;
            if (e - k is >= 7 and <= 40 && k > 1 && s[k - 1] == (byte)' ' && s[Math.Max(0, k - 160)..k].LastIndexOf((byte)'[') >= 0) return true;
        }
        return false;
    }

    /// <summary>Claude Code's own summary of git commands. Only in newer versions and mostly in main conversations.</summary>
    void GitOperation(ReadOnlySpan<byte> line, Slice result, Call c, DateTimeOffset? at, int firstAction, int firstCommit)
    {
        var j = new Utf8JsonReader(result.Of(line));
        if (!j.Read() || j.TokenType != JsonTokenType.StartObject) return;
        while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
        {
            bool git = j.ValueTextEquals("gitOperation"u8);
            j.Read();
            if (!git || j.TokenType != JsonTokenType.StartObject) { j.Skip(); continue; }
            while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
            {
                var kind = j.GetString();
                j.Read();
                if (j.TokenType != JsonTokenType.StartObject) { j.Skip(); continue; }
                string? sha = null, branch = null, reference = null, action = null, url = null; long number = 0;
                while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
                    if (j.ValueTextEquals("sha"u8)) sha = Json.String(ref j);
                    else if (j.ValueTextEquals("branch"u8)) branch = Json.String(ref j);
                    else if (j.ValueTextEquals("ref"u8)) reference = Json.String(ref j);
                    else if (j.ValueTextEquals("action"u8)) action = Json.String(ref j);
                    else if (j.ValueTextEquals("url"u8)) url = Json.String(ref j);
                    else if (j.ValueTextEquals("number"u8)) number = Json.Long(ref j);
                    else { j.Read(); j.Skip(); }
                Add(kind, sha, branch, reference, action, url, (int)number);
            }
        }

        string? FolderOf(GitVerb verb)
        {
            for (int i = firstAction; i < _batch.GitActions.Count; i++) if (_batch.GitActions[i].Verb == verb) return _batch.GitActions[i].Folder;
            return c.Cwd;
        }

        void Add(string? kind, string? sha, string? branch, string? reference, string? action, string? url, int number)
        {
            switch (kind)
            {
                case "commit" when sha is { Length: >= 7 }:
                    for (int i = firstCommit; i < _batch.Commits.Count; i++) if (_batch.Commits[i].Sha.StartsWith(sha, StringComparison.OrdinalIgnoreCase) || sha.StartsWith(_batch.Commits[i].Sha, StringComparison.OrdinalIgnoreCase)) return;
                    _batch.Commits.Add(new(_file.SourceId, sha, branch, FolderOf(GitVerb.Commit), at));
                    break;
                case "push" when branch is { Length: > 0 }:
                    int push = _batch.GitActions.FindIndex(firstAction, a => a.Verb == GitVerb.Push && a.Branch is null);
                    if (push >= 0) _batch.GitActions[push] = _batch.GitActions[push] with { Branch = branch };
                    _batch.BranchLinks.Add(new(_file.SourceId, branch, FolderOf(GitVerb.Push), BranchRelation.Wrote, at));
                    break;
                case "branch" when reference is { Length: > 0 } && action is "merged" or "rebased" && !reference!.StartsWith("origin/", StringComparison.Ordinal):
                    _batch.BranchLinks.Add(new(_file.SourceId, reference, FolderOf(GitVerb.Commit), BranchRelation.Interacted, at));
                    break;
                case "pr" when url is { Length: > 0 } && number > 0 && action == "created":
                    _batch.PullRequests.Add(new(_file.SourceId, url, number, RepositoryOf(url), null, null, at));
                    break;
            }
        }
    }

    internal static string? RepositoryOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Segments is { Length: >= 4 } s ? s[1] + s[2].TrimEnd('/') : null;

    // ---------- batches ----------

    bool IsFull => _batch.Count + _paths.Count + _usage.Count >= (_commits < FirstBatches ? FirstRecords : BatchRecords) || _chars >= BatchChars;

    /// <summary>Moves what was collected for the file into the batch, together with the cursor.</summary>
    void EndPart(bool complete)
    {
        var id = _file.SourceId;
        if (_reset) _batch.ResetConversations.Add(id);
        foreach (var u in _usage.Values) _batch.Usage.Add(u);
        foreach (var ((path, use), s) in _paths) _batch.Paths.Add(new(id, path, use, Time(s.First), Time(s.Last), s.Count));
        // A call that still runs: its branch can exist already. The result comes with the same keys and completes the records.
        if (complete && _dirty) foreach (var (callId, c) in _pending) if (c.Kind == CallKind.Shell && GitCommandParser.MayContain(c.Text!)) AddGit(callId, c, StartOf(callId, c), null, null, null, out _, out _);
        if (_dirty) _batch.Conversations.Add(Conversation());
        _usage.Clear(); _paths.Clear();

        int head = (int)Math.Min(FileIdentity.HeadLength, _at);
        var hash = _old is { } o && !_reset && o.HeadLength == head ? o.HeadHash : FileIdentity.HeadHash(_handle, head);

        _s.Pending = _pending.Count == 0 ? null : [.. _pending.Values.Select(c => c.Offset).Distinct().OrderDescending().Take(64)];
        _s.Scripts = _scripts.Count == 0 ? null : [.. _scripts.Values];
        _s.Inner = _inner.Count == 0 ? null : [.. _inner.Values.Take(500)];
        // Without a write time, the next sync looks at the file again.
        var cursor = new FileCursor(_file.Path, _file.Length, _at, _fileId, head, hash, complete ? _file.WriteTicks : 0, JsonSerializer.Serialize(_s, ClaudeJson.Default.TranscriptState));
        if (_old is not null && _old.Path != _file.Path) _batch.Cursors.Add(new(_old.Path, 0, 0, "", 0, "", 0));
        _batch.Cursors.Add(cursor);
        _old = cursor; _reset = _dirty = false;
    }

    long StartOf(string callId, Call c) => c.IsVirtual && _inner.TryGetValue(callId, out var t) ? t.Start : c.Start;

    ConversationUpsert Conversation()
    {
        var u = new ConversationUpsert
        {
            SourceId = _file.SourceId, SourcePath = _file.Path, Model = _s.Model, StartedAt = Time(_s.First), LastActiveAt = Time(_s.Last), Tokens = _s.HasUsage ? TokenCoverage.Recorded : null
        };
        if (!_file.IsMain)
        {
            if (_s.Parent is null)
            {
                (_s.Parent, var title) = AgentMeta.Read(_file);
                if (title is not null) { _s.Title = ClaudeText.Redact(title); _s.TitleRank = 3; }
            }
            return u with { Kind = ConversationKind.Subagent, ParentSourceId = _s.Parent, Title = _s.Title, Folder = _s.Folder };
        }
        var d = desktop.Find(_file.SourceId, out bool isPrior);
        // The app's title wins. The transcript repeats its own title often, and that must not replace it.
        return u with
        {
            Title = isPrior && _s.TitleRank > 0 ? _s.Title : d?.Title ?? _s.Title, Folder = isPrior ? _s.Folder : d?.Cwd ?? _s.Folder, Branch = isPrior ? _s.StartBranch : d?.Branch ?? _s.StartBranch,
            Archived = d?.Archived, Note = isPrior ? DesktopIndex.PriorNote : desktop.WasMissing(_file.SourceId) ? "" : null
        };
    }

    /// <summary>Commits when enough was collected, or when the last commit was some time ago, so that the user sees progress.</summary>
    void CommitWhenFull() { if (IsFull || Environment.TickCount64 - _batchStart > (_commits < FirstBatches ? FirstMs : BatchMs)) Commit(); }

    public void Commit()
    {
        ct.ThrowIfCancellationRequested();
        if (!_batch.IsEmpty)
        {
            // The commit holds the write lock of the index. A thread with low priority would let everybody else wait for it on a busy computer.
            var thread = Thread.CurrentThread; var priority = thread.Priority;
            thread.Priority = ThreadPriority.Normal;
            try { quota.Commit(index, _batch, _rejected); } finally { thread.Priority = priority; }
            _commits++;
        }
        _batch = new(); _chars = 0; _rejected.Clear(); _batchStart = Environment.TickCount64;
    }

    static DateTimeOffset? Time(long ms) => ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
}

/// <summary>"agent-x.meta.json" beside the transcript of an agent.</summary>
static class AgentMeta
{
    public static (string Parent, string? Title) Read(TranscriptFile f)
    {
        string? parent = null, title = null;
        try
        {
            var bytes = SmallFile.Read(Path.ChangeExtension(f.Path, ".meta.json"));
            var j = new Utf8JsonReader(bytes);
            if (bytes.Length > 0 && j.Read() && j.TokenType == JsonTokenType.StartObject)
                while (j.Read() && j.TokenType == JsonTokenType.PropertyName)
                    if (j.ValueTextEquals("description"u8)) title = Json.String(ref j);
                    else if (j.ValueTextEquals("parentAgentId"u8)) parent = Json.String(ref j);
                    else { j.Read(); j.Skip(); }
        }
        catch (Exception e) when (Json.IsDamage(e)) { }
        return (string.IsNullOrEmpty(parent) ? f.SessionId : parent.StartsWith("agent-", StringComparison.Ordinal) ? parent : "agent-" + parent, string.IsNullOrWhiteSpace(title) ? null : title.Trim());
    }
}

static class SmallFile
{
    /// <summary>Whole content, or empty. These files are replaced by a rename, so a second try helps when one is locked for a moment.</summary>
    public static byte[] Read(string path, int retries = 0)
    {
        for (int i = 0; ; i++)
            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
                if (f.Length > 64 << 20) return [];
                var b = new byte[f.Length];
                int n = f.ReadAtLeast(b, b.Length, false);
                return n == b.Length ? b : b[..n];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (e is FileNotFoundException or DirectoryNotFoundException || i >= retries) return [];
                Thread.Sleep(100);
            }
    }
}
