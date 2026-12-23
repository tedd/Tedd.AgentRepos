using System.Collections.Concurrent;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Model;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Core.Storage;

public sealed partial class IndexStore
{
    /// <summary>The part of the index that one agent reader can use. Always the same object for an agent, so that a reader can keep what it knows about it.</summary>
    public IAgentIndex ForAgent(string agent) => _agentIndexes.GetOrAdd(agent, a => new AgentIndex(this, a));
    readonly ConcurrentDictionary<string, AgentIndex> _agentIndexes = new();

    sealed class AgentIndex(IndexStore store, string agent) : IAgentIndex
    {
        public FileCursor? GetCursor(string path) => store.Read(c =>
            Query(c, CursorSelect + " AND path=$p", MapCursor, ("$a", agent), ("$p", path)).FirstOrDefault());
        public IReadOnlyDictionary<string, FileCursor> GetCursors(string pathPrefix) => store.Read(c =>
            Query(c, CursorSelect + " AND path>=$p AND path<$q", MapCursor, ("$a", agent), ("$p", pathPrefix), ("$q", pathPrefix + char.MaxValue))
                .ToDictionary(x => x.Path, StringComparer.OrdinalIgnoreCase));
        public string? GetState(string key) => store.Read(c =>
            Scalar(c, "SELECT value FROM agent_state WHERE agent=$a AND key=$k", ("$a", agent), ("$k", key)) as string);
        public void Commit(ImportBatch batch) => store.Import(agent, batch);

        const string CursorSelect = "SELECT path,size,offset,file_id,head_length,head_hash,write_ticks,state FROM file_cursor WHERE agent=$a";
        static FileCursor MapCursor(SqliteDataReader r) => new(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetInt32(4), r.GetString(5), r.GetInt64(6), Str(r, 7));
    }

    /// <summary>One prepared statement that is used for many rows.</summary>
    sealed class Prepared : IDisposable
    {
        readonly SqliteCommand _k;
        public Prepared(SqliteConnection c, string sql, int args)
        {
            _k = c.CreateCommand();
            _k.CommandText = sql;
            for (int i = 1; i <= args; i++) { var p = _k.CreateParameter(); p.ParameterName = "$" + i; _k.Parameters.Add(p); }
        }
        void Bind(object?[] v) { for (int i = 0; i < v.Length; i++) _k.Parameters[i].Value = v[i] ?? DBNull.Value; }
        public int Run(params object?[] v) { Bind(v); return _k.ExecuteNonQuery(); }
        public object? Scalar(params object?[] v) { Bind(v); return _k.ExecuteScalar(); }
        public void Dispose() => _k.Dispose();
    }

    void Import(string agent, ImportBatch b)
    {
        if (b.IsEmpty) return;
        // Before the lock, because it takes longer than the writing of a small batch. Shortened after it: half a password does not look like one.
        var titles = b.Conversations.ConvertAll(v => v.Title is null ? null : Trim(SecretText.Hide(v.Title), 300));
        var texts = b.Messages.ConvertAll(m => m.Role == MessageRole.Tool ? Trim(SecretText.Hide(m.Text), 200) : SecretText.Hide(m.Text));
        var commands = b.GitActions.ConvertAll(g => Trim(SecretText.Hide(g.Command), 200));
        IReadOnlyCollection<long> changedRoots;
        // One at a time. So a small write, for example a mark of the user, waits only for the transaction of one batch.
        lock (_importLock)
        {
            Checkpoint();
            changedRoots = Store(agent, b, titles, texts, commands);
        }
        if (changedRoots.Count > 0) ConversationsChanged?.Invoke(changedRoots);
    }

    /// <summary>The transaction. Gives the main conversations that changed.</summary>
    HashSet<long> Store(string agent, ImportBatch b, List<string?> titles, List<string> texts, List<string> commands)
    {
        HashSet<long> changedRoots = [];
        bool records = false; // a row that the attribution keeps in memory is new or different
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var tx = _writer.BeginTransaction();
            var fresh = new Dictionary<string, long>();
            var created = new HashSet<long>();
            try
            {
                var c = _writer;
                var touched = new HashSet<long>();
                using var find = new Prepared(c, "SELECT id FROM conversation WHERE agent=$1 AND source_id=$2", 2);
                using var stub = new Prepared(c, "INSERT INTO conversation(agent, source_id) VALUES($1,$2) RETURNING id", 2);
                long Id(string sourceId)
                {
                    if (fresh.TryGetValue(sourceId, out var id) || _ids.TryGetValue((agent, sourceId), out id)) { touched.Add(id); return id; }
                    id = find.Scalar(agent, sourceId) is long found ? found : 0;
                    if (id == 0) { id = (long)stub.Scalar(agent, sourceId)!; created.Add(id); Exec(c, "UPDATE conversation SET root_id=id WHERE id=$i", ("$i", id)); }
                    fresh[sourceId] = id; touched.Add(id);
                    return id;
                }

                foreach (var s in b.ResetConversations)
                {
                    long id = Id(s);
                    foreach (var t in (string[])["message", "path_use", "git_action", "commit_claim"]) records |= Exec(c, $"DELETE FROM {t} WHERE conversation_id=$i", ("$i", id)) > 0 && t == "git_action";
                }

                if (b.Conversations.Count > 0)
                {
                    using var up = new Prepared(c, """
                        UPDATE conversation SET parent_source_id=coalesce($2,parent_source_id), kind=max(kind,$3), title=coalesce($4,title), model=coalesce($5,model),
                          folder=coalesce($6,folder), branch=coalesce($7,branch), remote_url=coalesce($8,remote_url),
                          started_ms=CASE WHEN started_ms IS NULL THEN $9 WHEN $9 IS NULL THEN started_ms ELSE min(started_ms,$9) END,
                          last_ms=CASE WHEN last_ms IS NULL THEN $10 WHEN $10 IS NULL THEN last_ms ELSE max(last_ms,$10) END,
                          archived=coalesce($11,archived), source_path=coalesce($12,source_path), tokens=coalesce($13,tokens), note=nullif(coalesce($14,note),'')
                        WHERE id=$1
                        """, 14);
                    foreach (var (v, title) in b.Conversations.Zip(titles))
                        up.Run(Id(v.SourceId), v.ParentSourceId, (int)v.Kind, title, v.Model, v.Folder is null ? null : PathNorm.Native(v.Folder) is { Length: > 0 } n ? n : v.Folder,
                            v.Branch, v.RemoteUrl, Ms(v.StartedAt), Ms(v.LastActiveAt), v.Archived is { } ar ? (ar ? 1 : 0) : null, v.SourcePath, v.Tokens is { } tk ? (int)tk : null, v.Note);
                    // The root of a subagent is the root of its parent. The parent can arrive later, thus its children are moved too.
                    foreach (var v in b.Conversations)
                    {
                        if (v.ParentSourceId is null || v.ParentSourceId == v.SourceId) continue;
                        long id = Id(v.SourceId), parent = Id(v.ParentSourceId);
                        long root = (long)Scalar(c, "SELECT root_id FROM conversation WHERE id=$i", ("$i", parent))!;
                        if (root == id) continue;
                        // A conversation that is new in this batch has no older records
                        records |= Exec(c, "UPDATE conversation SET root_id=$r WHERE (root_id=$i OR id=$i) AND root_id<>$r", ("$r", root), ("$i", id)) > (created.Contains(id) ? 1 : 0);
                        touched.Add(root);
                    }
                }

                if (b.Messages.Count > 0)
                {
                    using var up = new Prepared(c, """
                        INSERT INTO message(conversation_id,key_hash,seq,role,at_ms,text) VALUES($1,$2,$3,$4,$5,$6)
                        ON CONFLICT(conversation_id,key_hash) DO UPDATE SET text=excluded.text, seq=excluded.seq, at_ms=coalesce(excluded.at_ms,at_ms)
                        """, 6);
                    var counted = new HashSet<long>();
                    foreach (var (m, text) in b.Messages.Zip(texts))
                    {
                        long id = Id(m.SourceId); counted.Add(id);
                        up.Run(id, Hash(m.SourceKey), m.Seq, (int)m.Role, Ms(m.At), text);
                    }
                    using var count = new Prepared(c, """
                        UPDATE conversation SET (user_count, assistant_count) =
                          (SELECT coalesce(sum(role=0),0), coalesce(sum(role=1),0) FROM message WHERE conversation_id=$1) WHERE id=$1
                        """, 1);
                    foreach (var id in counted) count.Run(id);
                }

                if (b.Usage.Count > 0)
                {
                    using var up = new Prepared(c, """
                        INSERT INTO usage VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)
                        ON CONFLICT(key_hash) DO UPDATE SET
                          conversation_id=CASE WHEN excluded.owner_rank<owner_rank THEN excluded.conversation_id ELSE conversation_id END,
                          owner_rank=min(excluded.owner_rank,owner_rank), model=coalesce(excluded.model,model), at_ms=max(coalesce(excluded.at_ms,0),coalesce(at_ms,0)),
                          input=max(excluded.input,input), cache_write=max(excluded.cache_write,cache_write), cache_read=max(excluded.cache_read,cache_read), output=max(excluded.output,output)
                        """, 10);
                    foreach (var u in b.Usage) up.Run(Hash(agent + "|" + u.Key), Id(u.SourceId), agent, u.Model, Ms(u.At), u.Input, u.CacheWrite, u.CacheRead, u.Output, u.OwnerRank);
                }

                if (b.Paths.Count > 0)
                {
                    using var up = new Prepared(c, """
                        INSERT INTO path_use VALUES($1,$2,$3,$4,$5,$6)
                        ON CONFLICT(conversation_id,use,path_key) DO UPDATE SET count=count+excluded.count,
                          first_ms=CASE WHEN first_ms IS NULL THEN excluded.first_ms WHEN excluded.first_ms IS NULL THEN first_ms ELSE min(first_ms,excluded.first_ms) END,
                          last_ms=CASE WHEN last_ms IS NULL THEN excluded.last_ms WHEN excluded.last_ms IS NULL THEN last_ms ELSE max(last_ms,excluded.last_ms) END
                        """, 6);
                    foreach (var p in b.Paths)
                        if (PathNorm.Key(p.Path) is { Length: > 0 } key) up.Run(Id(p.SourceId), (int)p.Use, key, Ms(p.First ?? p.Last), Ms(p.Last ?? p.First), p.Count);
                }

                if (b.GitActions.Count > 0)
                {
                    using var up = new Prepared(c, """
                        INSERT INTO git_action VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)
                        ON CONFLICT(conversation_id,key_hash) DO UPDATE SET ended_ms=coalesce(excluded.ended_ms,ended_ms), succeeded=coalesce(excluded.succeeded,succeeded),
                          confirmed=max(excluded.confirmed,confirmed), started_ms=min(coalesce(excluded.started_ms,started_ms),coalesce(started_ms,excluded.started_ms))
                        WHERE (ended_ms, succeeded, confirmed, started_ms) IS NOT
                          (coalesce(excluded.ended_ms,ended_ms), coalesce(excluded.succeeded,succeeded), max(excluded.confirmed,confirmed), min(coalesce(excluded.started_ms,started_ms),coalesce(started_ms,excluded.started_ms)))
                        """, 12);
                    foreach (var (g, command) in b.GitActions.Zip(commands))
                        records |= up.Run(Id(g.SourceId), Hash(g.SourceKey), (int)g.Verb, g.Branch, NullIfEmpty(PathNorm.Key(g.Path)), NullIfEmpty(PathNorm.Key(g.Folder)), Ms(g.StartedAt), Ms(g.EndedAt),
                            g.Succeeded is { } ok ? (ok ? 1 : 0) : null, g.IsDynamic ? 1 : 0, g.Confirmed ? 1 : 0, command) > 0;
                }

                foreach (var x in b.Commits)
                    Exec(c, "INSERT INTO commit_claim VALUES($c,$s,$b,$f,$t) ON CONFLICT DO UPDATE SET at_ms=min(at_ms,excluded.at_ms)",
                        ("$c", Id(x.SourceId)), ("$s", x.Sha.ToLowerInvariant()), ("$b", x.Branch), ("$f", NullIfEmpty(PathNorm.Key(x.Folder))), ("$t", Ms(x.At)));
                foreach (var x in b.Worktrees)
                {
                    if (PathNorm.Key(x.Path) is not { Length: > 0 } key) continue;
                    if (x.SourceId is not null) Id(x.SourceId);
                    records |= Exec(c, """
                        INSERT INTO agent_worktree VALUES($a,$p,$t,$b,$s,$r,$i,$g,$k) ON CONFLICT DO UPDATE SET branch=coalesce(excluded.branch,branch),
                          source_branch=coalesce(excluded.source_branch,source_branch), repo_key=coalesce(excluded.repo_key,repo_key), source_id=coalesce(source_id,excluded.source_id), risk_ms=excluded.risk_ms
                        WHERE (branch, source_branch, repo_key, source_id, risk_ms) IS NOT
                          (coalesce(excluded.branch,branch), coalesce(excluded.source_branch,source_branch), coalesce(excluded.repo_key,repo_key), coalesce(source_id,excluded.source_id), excluded.risk_ms)
                        """, ("$a", agent), ("$p", key), ("$t", Ms(x.CreatedAt) ?? 0), ("$b", x.Branch), ("$s", x.SourceBranch),
                        ("$r", NullIfEmpty(PathNorm.Key(x.RepoPath))), ("$i", x.SourceId), ("$g", x.Registry), ("$k", Ms(x.DeletionRisk))) > 0;
                }
                foreach (var x in b.BranchLinks)
                    records |= Exec(c, "INSERT INTO branch_link VALUES($c,$b,$r,$l,$t) ON CONFLICT DO UPDATE SET at_ms=excluded.at_ms WHERE excluded.at_ms IS NOT NULL AND at_ms IS NOT excluded.at_ms",
                        ("$c", Id(x.SourceId)), ("$b", x.Branch), ("$r", PathNorm.Key(x.RepoPath)), ("$l", (int)x.Relation), ("$t", Ms(x.At))) > 0;
                foreach (var x in b.PullRequests)
                    Exec(c, """
                        INSERT INTO pull_request VALUES($u1,$u,$n,$r,$b,$s,$t) ON CONFLICT DO UPDATE SET branch=coalesce(excluded.branch,branch),
                          state=coalesce(excluded.state,state), at_ms=coalesce(excluded.at_ms,at_ms)
                        """, ("$u1", Id(x.SourceId)), ("$u", x.Url), ("$n", x.Number), ("$r", x.Repository), ("$b", x.Branch), ("$s", x.State), ("$t", Ms(x.At)));
                foreach (var q in b.Quota)
                    Exec(c, """
                        INSERT INTO quota VALUES($a,$w,$l,$u,$r,$e,$x,$t,$n) ON CONFLICT DO UPDATE SET label=excluded.label, used=excluded.used, resets_ms=excluded.resets_ms,
                          estimated=excluded.estimated, reached=excluded.reached, as_of_ms=excluded.as_of_ms, note=excluded.note WHERE excluded.as_of_ms>=as_of_ms
                        """, ("$a", agent), ("$w", q.Window), ("$l", q.Label), ("$u", q.UsedPercent), ("$r", Ms(q.ResetsAt)), ("$e", q.ResetIsEstimated ? 1 : 0),
                        ("$x", q.LimitReached ? 1 : 0), ("$t", Ms(q.AsOf)), ("$n", q.Note));
                foreach (var f in b.Cursors)
                    Exec(c, """
                        INSERT INTO file_cursor VALUES($a,$p,$s,$o,$i,$l,$h,$w,$x) ON CONFLICT DO UPDATE SET size=excluded.size, offset=excluded.offset, file_id=excluded.file_id,
                          head_length=excluded.head_length, head_hash=excluded.head_hash, write_ticks=excluded.write_ticks, state=excluded.state
                        """, ("$a", agent), ("$p", f.Path), ("$s", f.Size), ("$o", f.Offset), ("$i", f.FileId), ("$l", f.HeadLength), ("$h", f.HeadHash), ("$w", f.LastWriteUtcTicks), ("$x", f.State));
                foreach (var (k, v) in b.State)
                    Exec(c, "INSERT INTO agent_state VALUES($a,$k,$v) ON CONFLICT DO UPDATE SET value=excluded.value", ("$a", agent), ("$k", k), ("$v", v));

                using (var root = new Prepared(c, "SELECT root_id FROM conversation WHERE id=$1", 1))
                    foreach (var id in touched) if (root.Scalar(id) is long r) changedRoots.Add(r);
                tx.Commit();
            }
            catch { try { tx.Rollback(); } catch (SqliteException) { } throw; }
            foreach (var (s, id) in fresh) _ids[(agent, s)] = id;
            if (records) Interlocked.Increment(ref _recordsVersion);
            Interlocked.Increment(ref _version);
        }
        return changedRoots;
    }

    static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
    static string Trim(string s, int max) => s.Length <= max ? s : string.Concat(s.AsSpan(0, char.IsHighSurrogate(s[max - 2]) ? max - 2 : max - 1).TrimEnd(), "…");
}
