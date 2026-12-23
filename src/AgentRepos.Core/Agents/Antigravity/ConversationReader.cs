using System.Text;
using AgentRepos.Core.Model;
using AgentRepos.Core.Storage;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Core.Agents.Antigravity;

/// <summary>Reads one conversation database in pieces. Each piece becomes one transaction of the index.</summary>
sealed class ConversationReader(IReadOnlyList<AntigravityStore> stores, ConversationFile file, ConversationSummary? summary, bool forkParentKnown, bool hadNote, ModelNames models)
{
    const int MaxRecords = 3000, MaxChars = 4_000_000, MaxPending = 200;

    // Step types and states of Antigravity's own schema.
    const int UserInput = 14, Assistant = 15, Error = 17, OldCommand = 21, Checkpoint = 23;
    const int Done = 3, Cleared = 5, Failed = 7;
    static bool IsFinished(int status) => status is Done or 4 or Cleared or 6 or Failed or 12;

    Transcript? _transcript;

    /// <param name="More">The conversation goes on after <paramref name="Next"/>.</param>
    public sealed record Piece(ImportBatch Batch, ReadPosition Next, bool More);

    /// <param name="from">Null for the first read.</param>
    public Piece Read(ReadPosition? from, CancellationToken ct) => ForeignDb.Read(file.Path, db => { using var run = new Run(this, db, ct); return run.Execute(from); });

    /// <summary>One attempt. It has its own batch, so that a repeated attempt cannot count something twice.</summary>
    sealed class Run : IDisposable
    {
        readonly ConversationReader _owner;
        readonly SqliteConnection _db;
        readonly CancellationToken _ct;
        readonly ConversationSummary _head;
        readonly string _id;
        readonly ImportBatch _batch = new();
        readonly Dictionary<(string Path, PathUse Use), (DateTimeOffset? First, DateTimeOffset? Last, int Count)> _paths = [];
        readonly List<(UsageUpsert Usage, int Model)> _usage = [];
        readonly List<int> _pending = [];
        readonly SqliteCommand _payload;
        SqliteDataReader? _payloadRow;
        List<Transcript.Call>? _calls;
        DateTimeOffset? _first, _last;
        string? _question;
        int _anchor = -1, _chars, _steps, _from = -1;
        long _anchorMs;

        public Run(ConversationReader owner, SqliteConnection db, CancellationToken ct)
        {
            (_owner, _db, _ct, _id) = (owner, db, ct, owner.File.Id);
            _head = owner.Summary ?? ReadHead();
            _payload = db.CreateCommand();
            _payload.CommandText = "SELECT step_payload FROM steps WHERE idx=$i";
            _payload.Parameters.Add("$i", SqliteType.Integer);
        }

        public void Dispose() { _payloadRow?.Dispose(); _payload.Dispose(); }

        public Piece Execute(ReadPosition? from)
        {
            var trajectory = Scalar("SELECT trajectory_id FROM trajectory_meta LIMIT 1") as string ?? "";
            if (from is not null && IsRewritten(from, trajectory)) from = null;
            bool isFirst = from is null;
            // Also removes the text from the search index of Antigravity, if there is any for this conversation.
            if (isFirst) _batch.ResetConversations.Add(_id);
            from ??= ReadPosition.Start with { Trajectory = trajectory };
            (_anchor, _anchorMs, _from) = (from.AnchorIdx, from.AnchorMs, from.Last);

            const string columns = "SELECT idx, step_type, status, metadata, CASE WHEN step_type IN (14,15,17) THEN step_payload END FROM steps ";
            int last = from.Last;
            bool more = false;
            using (var k = Command(columns + "WHERE idx=$i", ("$i", 0)))
                foreach (int i in from.Pending)
                {
                    k.Parameters[0].Value = i;
                    using var r = k.ExecuteReader();
                    if (r.Read()) Step(r, again: true);
                }
            using (var k = Command(columns + "WHERE idx>$l ORDER BY idx", ("$l", last)))
            using (var r = k.ExecuteReader())
                while (r.Read())
                {
                    _ct.ThrowIfCancellationRequested();
                    // Stop only before a new turn, so that a cleared call and its result are in the same piece.
                    if (last > from.Last && Int(r, 1) is UserInput or Assistant && (_batch.Count + _usage.Count >= MaxRecords || _chars >= MaxChars)) { more = true; break; }
                    Step(r, again: false);
                    last = Int(r, 0);
                }

            if (isFirst || _steps > 0) Finish(from, isFirst);
            var pending = _pending.Count <= MaxPending ? _pending : _pending[^MaxPending..];
            return new(_batch, new(trajectory, last, _anchor, _anchorMs, isFirst || _steps > 0 ? _head.Workspaces.Count : from.Folders, [.. pending]), more);
        }

        void Finish(ReadPosition from, bool isFirst)
        {
            _owner.Models.Learn(_db, [.. _usage.Select(u => u.Model).Where(n => n != 0).Distinct()]);
            foreach (var (u, n) in _usage) _batch.Usage.Add(u with { Model = _owner.Models[n] });
            for (int i = 0; i < _head.Workspaces.Count; i++)
                // Counted once. Later steps only move the time.
                Touch(_head.Workspaces[i].Folder, PathUse.WorkingFolder, i < from.Folders ? _last : _head.Created ?? _first, _last, i < from.Folders ? 0 : 1);
            foreach (var ((path, use), t) in _paths) _batch.Paths.Add(new(_id, path, use, t.First, t.Last, t.Count));

            var up = _owner.Summary is null ? _head.ToUpsert() with { Title = isFirst ? _head.Title ?? ConversationSummary.FirstLine(_question) : null } : _head.ToUpsert();
            _batch.Conversations.Add(up with
            {
                StartedAt = up.StartedAt ?? _first, LastActiveAt = _last ?? up.LastActiveAt, SourcePath = _owner.File.Path,
                Model = _usage.Count > 0 ? _owner.Models[_usage[^1].Model] : null, Tokens = _usage.Count > 0 ? TokenCoverage.Recorded : null,
                Note = isFirst && _owner.HadNote ? "" : null
            });
        }

        /// <summary>True when the user went back to an earlier step, or when this is another conversation with the same id.</summary>
        bool IsRewritten(ReadPosition p, string trajectory)
        {
            if (p.Trajectory != trajectory || Scalar("SELECT max(idx) FROM steps") is not long max || max < p.Last) return true;
            if (p.AnchorIdx < 0) return false;
            using var k = Command("SELECT metadata FROM steps WHERE idx=$i", ("$i", p.AnchorIdx));
            using var r = k.ExecuteReader();
            return !r.Read() || (IndexStore.Ms(new StepMeta(Blob(r, 0)).Created) ?? 0) != p.AnchorMs;
        }

        /// <summary>For a conversation that the summary database does not list (yet).</summary>
        ConversationSummary ReadHead()
        {
            if (!ForeignDb.HasTable(_db, "trajectory_metadata_blob")) return new() { Id = _id };
            using var k = Command("SELECT data FROM trajectory_metadata_blob LIMIT 1");
            using var r = k.ExecuteReader();
            return ConversationSummary.DecodeTrajectory(_id, r.Read() ? Blob(r, 0) : default);
        }

        // ---------- steps ----------

        void Step(SqliteDataReader r, bool again)
        {
            int idx = Int(r, 0), type = Int(r, 1), status = Int(r, 2);
            var m = new StepMeta(Blob(r, 3));
            _steps++;
            if (!IsFinished(status)) _pending.Add(idx);
            else if (idx > _anchor && m.Created is { } t) (_anchor, _anchorMs) = (idx, IndexStore.Ms(t)!.Value);

            // A fork starts with a copy of the steps of its parent. The text belongs to both, the work only to the parent.
            bool copied = _head.Created is { } born && m.Created < born.AddSeconds(-1);
            if (!copied)
            {
                if (m.Created is { } c && (_first is null || c < _first)) _first = c;
                if ((m.Completed ?? m.Created) is { } e && (_last is null || e > _last)) _last = e;
            }
            if (type is Assistant or Checkpoint) Usage(idx, m, copied);
            // Cleared after it was imported: the index knows more than the database.
            if (again && status == Cleared) return;

            switch (type)
            {
                case UserInput:
                {
                    var text = UserText(Pb.Get(Blob(r, 4), 19));
                    _question ??= text;
                    // The first text of a subagent comes from the agent that started it, not from a person.
                    Message(idx, _head.IsSubagent ? MessageRole.Notice : MessageRole.User, text, m.Created);
                    break;
                }
                case Assistant:
                    Message(idx, MessageRole.Assistant, Pb.Str(Blob(r, 4), 20, 1), m.Created);
                    _calls = status == Cleared && ClearedSteps().Calls(idx) is { } calls ? [.. calls] : null;
                    break;
                case Error:
                {
                    var error = Pb.Get(Blob(r, 4), 24, 3);
                    var text = Pb.Str(error, 1) is { Length: > 0 } s ? s : Pb.Str(error, 2);
                    Message(idx, MessageRole.Notice, Private.Hide(text.Length > 500 ? text[..500] : text), m.Created);
                    if (!copied && m.Created is { } at && ToolOutput.IsQuotaReached(text, out var wait))
                        _batch.Quota.Add(new("individual", "Individual quota", 100, wait is null ? null : at + wait, false, true, at,
                            "Antigravity does not store its quota on this computer. This is its last message that the quota was reached."));
                    break;
                }
                default:
                    if (!m.ToolName.IsEmpty) Tool(idx, type, status, m, copied && _owner.ForkParentKnown);
                    break;
            }
        }

        /// <summary>Files that the user attached and settings are left out. Comments on a document are text of the user.</summary>
        static string UserText(ReadOnlySpan<byte> input)
        {
            var sb = new StringBuilder(Pb.Str(input, 2));
            // Always the case for cleared steps.
            if (sb.Length == 0) AppendAll(sb, input, 3, 1, "");
            AppendAll(sb, input, 7, 4, "\n");
            return sb.ToString();
        }

        static void AppendAll(StringBuilder sb, ReadOnlySpan<byte> message, int list, int field, string separator)
        {
            var r = new Pb(message);
            while (r.Next())
                if (r.Field == list && r.Wire == 2 && Pb.Str(r.Bytes, field) is { Length: > 0 } s) sb.Append(sb.Length > 0 ? separator : "").Append(s);
        }

        void Message(int idx, MessageRole role, string text, DateTimeOffset? at)
        {
            text = text.Trim();
            if (text.Length == 0) return;
            _chars += text.Length;
            _batch.Messages.Add(new(_id, StepKey(idx), idx, role, text, at));
        }

        void Usage(int idx, in StepMeta m, bool copied)
        {
            if (m.Usage.IsEmpty) return;
            long input = 0, output = 0, write = 0, read = 0;
            int model = m.Model;
            string? call = null;
            var r = new Pb(m.Usage);
            while (r.Next())
                switch (r.Field)
                {
                    case 1 when r.Wire == 0: model = (int)r.Varint; break;
                    case 2 when r.Wire == 0: input = (long)r.Varint; break;
                    case 3 when r.Wire == 0: output = (long)r.Varint; break;   // with the thinking tokens
                    case 4 when r.Wire == 0: write = (long)r.Varint; break;
                    case 5 when r.Wire == 0: read = (long)r.Varint; break;
                    case 11 when r.Wire == 2: call = Encoding.UTF8.GetString(r.Bytes); break;
                }
            // A fork repeats the records of its parent. The id of the response makes them count once.
            _usage.Add((new(string.IsNullOrEmpty(call) ? _id + "#" + idx : call, _id, null, m.Created, input, write, read, output, copied ? 1 : 0), model));
        }

        // ---------- tools ----------

        void Tool(int idx, int type, int status, in StepMeta m, bool copied)
        {
            var name = Encoding.UTF8.GetString(m.ToolName);
            var call = TakeCall(name);
            var old = status == Cleared ? ClearedSteps().ResultOf(idx) : null;
            var args = m.ToolArgs.IsEmpty ? call?.Args ?? ToolArgs.None : ToolArgs.Parse(m.ToolArgs);
            _batch.Messages.Add(new(_id, StepKey(idx), idx, MessageRole.Tool, args.Describe(name), m.Created));
            if (copied) return;

            // Paths are counted, so only once per step: when it is finished.
            if (status is Done or Cleared && old?.Failed != true && ToolArgs.ChangesFile(name) && Absolute(args.EditPath) is { } edited && !IsOwnFile(edited))
                Touch(edited, PathUse.Edit, m.Created, m.Created, 1);
            if (name != "run_command") return;
            var cwd = Absolute(args.Cwd);
            if (cwd is not null && IsFinished(status)) Touch(cwd, PathUse.WorkingFolder, m.Created, m.Created, 1);
            Shell(idx, type, status, m, args.Command ?? "", cwd ?? _head.Folder, old);
        }

        void Shell(int idx, int type, int status, in StepMeta m, string command, string? folder, Transcript.Result? old)
        {
            bool git = GitCommandParser.MayContain(command), makesPr = ToolOutput.PullRequestCreate().IsMatch(command);
            string? output = old?.Output;
            int? exit = old?.ExitCode;
            if (status != Cleared)
            {
                ReadOnlySpan<byte> payload = Payload(idx), text;
                string full = "";
                if (type == OldCommand)
                {
                    var c = Pb.Get(payload, 28);
                    text = Pb.Get(c, 21, 1);
                    // Written also when it is 0. Without it, the command did not finish.
                    exit = Number(c, 6);
                }
                else
                {
                    var c = Pb.Get(payload, 140, 2);
                    text = Pb.Get(c, 1);
                    full = Pb.Str(c, 7);
                    exit = ToolOutput.ExitCode(text);
                }
                if (makesPr || ToolOutput.HasGitFact(text)) output = Encoding.UTF8.GetString(text);
                else if (git && exit == 0 && command.Contains("commit", StringComparison.Ordinal)) output = FullOutput(full);
            }
            if (!git && output is null) return;
            bool? ok = status == Failed ? false : status is Done or Cleared ? ToolOutput.Succeeded(command, exit) : null;
            DateTimeOffset? start = m.Started ?? m.Created, end = IsFinished(status) ? m.Completed : null;
            int first = _batch.GitActions.Count;
            GitFacts.Add(_batch, _id, StepKey(idx), command, folder, start, end, ok, output);
            for (int i = first; i < _batch.GitActions.Count; i++) _batch.GitActions[i] = _batch.GitActions[i] with { Command = Private.Hide(_batch.GitActions[i].Command) };
            if (makesPr && output is not null && ToolOutput.PullRequestUrl().Matches(output) is { Count: > 0 } urls)
            {
                var u = urls[^1];
                var head = ToolOutput.PullRequestHead().Match(command) is { Success: true } h && !h.Groups["b"].Value.Contains('$') ? h.Groups["b"].Value : null;
                _batch.PullRequests.Add(new(_id, u.Value, int.Parse(u.Groups["n"].Value), u.Groups["r"].Value, head, null, end ?? start));
            }
        }

        /// <summary>The next call with this name in the last assistant step. Only cleared steps need it.</summary>
        Transcript.Call? TakeCall(string name)
        {
            int i = _calls?.FindIndex(c => c.Name == name) ?? -1;
            if (i < 0) return null;
            var call = _calls![i];
            _calls.RemoveAt(i);
            return call;
        }

        Transcript ClearedSteps()
        {
            if (_owner._transcript is { } t) return t;
            var wanted = new HashSet<int>();
            using (var k = Command("SELECT idx FROM steps WHERE status=5 AND idx>$l AND step_type NOT IN (14,23,90,101)", ("$l", _from)))
            using (var r = k.ExecuteReader())
                while (r.Read()) wanted.Add(r.GetInt32(0));
            return _owner._transcript = Transcript.Load(_owner.Stores.Select(s => s.Logs(_id)), wanted, _ct);
        }

        /// <summary>Long output is cut in the database. The whole text is then in a file of the same step.</summary>
        string? FullOutput(string uri)
        {
            var path = PathNorm.Native(uri);
            if (path.Length == 0 || !IsOwnFile(path)) return null;
            try
            {
                var f = new FileInfo(path);
                if (!f.Exists || f.Length > 4_000_000) return null;
                using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var b = new byte[f.Length];
                int n = s.ReadAtLeast(b, b.Length, throwOnEndOfStream: false);
                return ToolOutput.HasGitFact(b.AsSpan(0, n)) ? Encoding.UTF8.GetString(b, 0, n) : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }

        bool IsOwnFile(string path)
        {
            var key = PathNorm.Key(path);
            return _owner.Stores.Any(s => PathNorm.IsUnder(key, PathNorm.Key(s.Brain)));
        }

        string? Absolute(string? path) =>
            string.IsNullOrWhiteSpace(path) ? null
            : PathNorm.Native(path) is { Length: > 0 } p ? p
            : _head.Folder is { } f && PathNorm.Native(f + "/" + path) is { Length: > 0 } q ? q : null;

        void Touch(string path, PathUse use, DateTimeOffset? first, DateTimeOffset? last, int count)
        {
            var key = (PathNorm.Key(path), use);
            var o = _paths.GetValueOrDefault(key);
            _paths[key] = (o.First is null || first < o.First ? first ?? o.First : o.First, o.Last is null || last > o.Last ? last ?? o.Last : o.Last, o.Count + count);
        }

        // ---------- SQLite ----------

        static string StepKey(int idx) => "s" + idx;

        /// <summary>Memory of SQLite, without a copy. Valid until the next row.</summary>
        static ReadOnlySpan<byte> Blob(SqliteDataReader r, int i) => SQLitePCL.raw.sqlite3_column_blob(r.Handle, i);
        static int Int(SqliteDataReader r, int i) => SQLitePCL.raw.sqlite3_column_int(r.Handle, i);

        ReadOnlySpan<byte> Payload(int idx)
        {
            _payloadRow?.Dispose();
            _payload.Parameters[0].Value = idx;
            _payloadRow = _payload.ExecuteReader();
            return _payloadRow.Read() ? Blob(_payloadRow, 0) : default;
        }

        SqliteCommand Command(string sql, params (string Name, object Value)[] args)
        {
            var k = _db.CreateCommand();
            k.CommandText = sql;
            foreach (var (n, v) in args) k.Parameters.AddWithValue(n, v);
            return k;
        }

        object? Scalar(string sql) { using var k = Command(sql); return k.ExecuteScalar(); }

        static int? Number(ReadOnlySpan<byte> message, int field)
        {
            var r = new Pb(message);
            while (r.Next()) if (r.Field == field && r.Wire == 0) return (int)r.Varint;
            return null;
        }
    }

    IReadOnlyList<AntigravityStore> Stores => stores;
    ConversationFile File => file;
    ConversationSummary? Summary => summary;
    bool ForkParentKnown => forkParentKnown;
    bool HadNote => hadNote;
    ModelNames Models => models;

    /// <summary>The parts of steps.metadata that are used. The spans point into the memory of SQLite.</summary>
    readonly ref struct StepMeta
    {
        public readonly DateTimeOffset? Created, Completed, Started;
        public readonly ReadOnlySpan<byte> ToolName, ToolArgs, Usage;
        public readonly int Model;

        public StepMeta(ReadOnlySpan<byte> metadata)
        {
            var r = new Pb(metadata);
            while (r.Next())
                switch (r.Field)
                {
                    case 1 when r.Wire == 2: Created = Pb.Time(r.Bytes); break;
                    case 8 when r.Wire == 2: Completed = Pb.Time(r.Bytes); break;
                    case 32 when r.Wire == 2: Started = Pb.Time(r.Bytes); break;
                    case 9 when r.Wire == 2: Usage = r.Bytes; break;
                    case 11 when r.Wire == 0: Model = (int)r.Varint; break;
                    case 4 when r.Wire == 2: ToolName = Pb.Get(r.Bytes, 2); ToolArgs = Pb.Get(r.Bytes, 3); break;
                }
        }
    }
}
