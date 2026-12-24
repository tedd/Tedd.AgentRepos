using System.Text.RegularExpressions;
using AgentRepos.Core.Agents;
using AgentRepos.Core.Git;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Tracking;

/// <summary>
/// Collects evidence for each branch and worktree and gives points for it. The strongest evidence decides, further evidence adds little,
/// so weak evidence never becomes "certain". Evidence that is missing is not evidence for the user: then there is no entry.
/// </summary>
public sealed partial class Attributor : IAttributor
{
    volatile Records? _records;

    public IReadOnlyDictionary<string, ItemAttribution> Attribute(RepoSnapshot snapshot, IReadOnlyList<CommitInfo> openCommits, IEvidenceStore evidence)
    {
        if (snapshot.State != RepoState.Ok) return new Dictionary<string, ItemAttribution>();
        var r = _records;
        if (r is null || r.Store != evidence || r.Version != evidence.RecordsVersion) _records = r = new(evidence);
        return new Run(snapshot, openCommits, r).Execute();
    }

    /// <summary>The records that every repository needs. They are read again only after one of them has changed: the index changes with every message of an agent.</summary>
    sealed class Records(IEvidenceStore store)
    {
        public readonly IEvidenceStore Store = store;
        // Read first: a change during the next lines gives a new version, so these records are not used again.
        public readonly long Version = store.RecordsVersion;
        public readonly List<GitActionRow> Actions = [.. store.GetRefActions().OrderBy(a => a.StartedAt ?? DateTimeOffset.MinValue)];
        public readonly IReadOnlyList<AgentWorktreeRow> Registry = store.GetAgentWorktrees();
        public readonly IReadOnlyList<BranchLinkRow> Links = store.GetBranchLinks();
    }

    internal static ClaimLevel LevelOf(int score) => score >= 90 ? ClaimLevel.Certain : score >= 50 ? ClaimLevel.Probable : score >= 25 ? ClaimLevel.Possible : ClaimLevel.Unknown;

    /// <summary>Highest points plus 8 for each further kind of evidence. Below 90 the sum stays below "certain".</summary>
    internal static List<(string Agent, int Score)> Judge(IEnumerable<(string Agent, int Points)> creatorEvidence) =>
        [.. creatorEvidence.GroupBy(e => e.Agent)
            .Select(g => { int top = g.Max(e => e.Points); return (g.Key, Score: Math.Min(top >= 90 ? 99 : 89, top + 8 * (g.Count() - 1))); })
            .OrderByDescending(x => x.Score)];

    internal const int Disputed = 20;
    const long Minute = 60_000, Fresh = 10 * Minute, NearTime = 15 * Minute;

    /// <summary>When a branch was born, compared with the worktree that has it now. A worktree can change its branch.</summary>
    enum Born { Unknown, Same, Later, Earlier }

    sealed record Proof(string Agent, long? Conversation, DateTimeOffset? At, string Text);

    sealed class WorktreeFacts
    {
        public required WorktreeInfo Info; public required string Key; public long? Time;
        public List<PathUseRow> Edits = [];
        public List<Proof> Proofs = [];
        public string? PathAgent;
        public BranchInfo? Branch;
        public Born BranchBorn;
        public bool BranchIsCopy;
    }

    sealed class Tally { public int Commits, Edits; public long First = long.MaxValue, Last; }

    /// <summary>The evidence for one branch or worktree.</summary>
    sealed class Item
    {
        public readonly Dictionary<(string Agent, string Code), EvidenceLine> Lines = [];
        public readonly Dictionary<(string Agent, long Conversation), Tally> Work = [];
        public long LastActivity;

        /// <summary>One line per agent and code. Many weak hints of the same kind are not more proof than one.</summary>
        public void Creator(string agent, string code, int points, string text, DateTimeOffset? at = null, long? conversation = null)
        {
            if (!Lines.TryGetValue((agent, code), out var old) || points > old.Points) Lines[(agent, code)] = new(agent, true, points, code, text, at, conversation);
        }

        public void Creator(TimedAction a, string code, int points, string text)
        {
            Creator(a.Row.Agent, code, points, text, a.Row.StartedAt, a.Row.ConversationId);
            if (a.Start is { } s) LastActivity = Math.Max(LastActivity, a.IsLong ? s : Math.Min(a.End, s + 10 * Minute));
        }

        /// <param name="conversation">0 when it is not known.</param>
        public void Worked(string agent, long conversation, int commits, int edits, long? first, long? last)
        {
            if (!Work.TryGetValue((agent, conversation), out var t)) Work[(agent, conversation)] = t = new();
            t.Commits += commits; t.Edits += edits;
            if (first is { } f && f < t.First) t.First = f;
            if (last is not { } l) return;
            if (l > t.Last) t.Last = l;
            if (commits + edits > 0 && l > LastActivity) LastActivity = l;
        }
    }

    sealed partial class Run
    {
        readonly RepoSnapshot _snapshot;
        readonly IEvidenceStore _store;
        readonly RepoCommands _commands;
        readonly CommitOwners _commits;
        readonly ILookup<string, AgentWorktreeRow> _registryByPath, _registryByBranch;
        readonly ILookup<string, BranchLinkRow> _links;
        readonly Dictionary<string, WorktreeFacts> _worktrees = new(StringComparer.Ordinal);
        readonly Dictionary<long, string?> _titles = [];

        public Run(RepoSnapshot snapshot, IReadOnlyList<CommitInfo> openCommits, Records records)
        {
            _snapshot = snapshot; _store = records.Store;
            var registry = records.Registry;
            _commands = new(snapshot, records.Actions, registry);
            _commits = new(snapshot, openCommits, _commands.Folders, _store);
            _registryByPath = registry.ToLookup(r => r.PathKey, StringComparer.Ordinal);
            _registryByBranch = registry.Where(r => r.Branch is not null && (_commands.Folders.TryRoot(r.RepoPathKey, out _) || _commands.Folders.TryRoot(r.PathKey, out _))).ToLookup(r => r.Branch!, StringComparer.Ordinal);
            _links = records.Links.Where(l => _commands.Folders.PlaceOf(l.RepoPathKey) != Place.Elsewhere).ToLookup(l => l.Branch, StringComparer.Ordinal);
        }

        public Dictionary<string, ItemAttribution> Execute()
        {
            var result = new Dictionary<string, ItemAttribution>(StringComparer.Ordinal);
            var branches = new Dictionary<string, BranchInfo>(StringComparer.Ordinal);
            foreach (var b in _snapshot.Branches) branches.TryAdd(b.Name, b);
            var keys = _snapshot.Worktrees.Select(w => PathNorm.Key(w.Path)).ToList();
            foreach (var w in _snapshot.Worktrees)
            {
                var key = PathNorm.Key(w.Path);
                if (key.Length == 0) continue;
                if (w.IsMain) { if (MainCheckout(w, key, branches) is { } m) result[w.Key] = m; continue; }
                var f = _worktrees[w.Id] = ReadFacts(w, key, w.Branch is null ? null : branches.GetValueOrDefault(w.Branch), [.. keys.Where(k => k.Length > key.Length && PathNorm.IsUnder(k, key))]);
                if (Worktree(f, keys) is { } a) result[w.Key] = a;
            }
            foreach (var b in _snapshot.Branches) if (!b.IsLocalBranch && Branch(b) is { } a) result[b.Key] = a;
            foreach (var h in _snapshot.Hidden) if (h.Ref.StartsWith("refs/codex/", StringComparison.Ordinal)) result[ItemKeys.Hidden(h.Ref)] = new()
            {
                Creator = new(AgentIds.Codex, ClaimLevel.Probable, null, null, null), Evidence = [new(AgentIds.Codex, true, 85, "E4", "Codex keeps its snapshots at this place.", null, null)]
            };
            return result;
        }

        // ---------- worktrees ----------

        WorktreeFacts ReadFacts(WorktreeInfo w, string key, BranchInfo? branch, IReadOnlyList<string> nested)
        {
            var f = new WorktreeFacts { Info = w, Key = key, Time = TimeOf(w.CreatedAt, w.CreatedSource), PathAgent = NameHints.FromWorktreePath(key), Branch = branch };
            if (branch is not null)
            {
                f.BranchIsCopy = IsCopy(branch);
                if (branch is { CreatedSource: DateSource.Reflog, CreatedAt: { } c } && f.Time is { } t)
                {
                    long d = c.ToUnixTimeMilliseconds() - t;
                    f.BranchBorn = d < -Fresh ? Born.Earlier : d > Fresh ? Born.Later : Math.Abs(d) <= 10_000 ? Born.Same : Born.Unknown;
                }
            }
            // The path can be used again after a worktree was deleted. Older edits belong to the earlier one.
            f.Edits = [.. _store.GetEdits(key, nested).Where(e => !IsBefore(e.Last, f.Time))];

            foreach (var g in _registryByPath[key].Where(r => !IsBefore(r.CreatedAt, f.Time)).GroupBy(r => r.Agent))
            {
                // Several conversations can use one worktree. The first one made it.
                var r = g.MinBy(x => x.CreatedAt ?? DateTimeOffset.MaxValue)!;
                f.Proofs.Add(new(r.Agent, r.ConversationId ?? g.Select(x => x.ConversationId).FirstOrDefault(x => x is not null), r.CreatedAt, "This folder is in " + r.Registry + "."));
            }
            if (w.CodexThreadId is { Length: > 0 } thread)
                f.Proofs.Add(new(AgentIds.Codex, _store.FindConversation(AgentIds.Codex, thread), w.CreatedAt, "Codex wrote the id of its conversation into this worktree."));
            if (w.ClaudeDesktopMark) f.Proofs.Add(new(AgentIds.Claude, null, w.CreatedAt, "The Claude app left its mark in this worktree."));
            if ((Subagent(w.Id) ?? Subagent(key[(key.LastIndexOf('/') + 1)..])) is { } sub)
                f.Proofs.Add(new(AgentIds.Claude, sub, w.CreatedAt, "The folder has the id of a Claude subagent."));
            return f;
        }

        ItemAttribution? Worktree(WorktreeFacts f, List<string> keys)
        {
            var it = new Item();
            var named = _commands.NamingPath(f.Key).ToList();
            if (f.Info.Branch is { } branch)
            {
                // One command made both, or a "worktree add" with this branch and a variable as the path.
                string[] names = f.Branch is { } b ? [b.Name, .. b.FormerNames] : [branch];
                foreach (var a in names.SelectMany(_commands.NamingBranch))
                    if (a.CanCreate && a.LiteralPath is null && (a.Row.Verb == GitVerb.WorktreeAdd || f.BranchBorn == Born.Same)) named.Add(a);
            }
            Commands(it, named, f.Time, true, false, true);

            foreach (var p in f.Proofs) it.Creator(p.Agent, "E3", 95, p.Text, p.At, p.Conversation);
            if (f.PathAgent is { } home) it.Creator(home, "E4", 85, "The folder is in the place where " + Name(home) + " keeps its worktrees.");
            // The name of the branch tells about the worktree only when both were made together.
            if (f is { BranchBorn: Born.Same, BranchIsCopy: false, Branch: { } made }) Names(it, made, true);
            Edits(it, f.Edits, true, "this worktree");

            Commits(it, f.Info.Head, f.Time - 5000, false);
            foreach (var s in _store.GetSessions(f.Key, [.. keys.Where(k => k.Length > f.Key.Length && PathNorm.IsUnder(k, f.Key))]))
                if (!IsBefore(s.Last, f.Time)) it.Worked(s.Agent, s.ConversationId, 0, 0, Ms(s.First), Ms(s.Last));
            return Finish(it, f.Time is null ? null : f.Info.CreatedAt, "worktree");
        }

        /// <summary>
        /// Several agents and the user change the main checkout, so there is no creator. Each changed file is given to the last agent that
        /// edited it, if that edit is not in a commit yet.
        /// </summary>
        ItemAttribution? MainCheckout(WorktreeInfo w, string key, Dictionary<string, BranchInfo> branches)
        {
            if (w.Work is not { IsDirty: true, Files.Count: > 0 } work) return null;
            var head = w.Branch is not null && branches.TryGetValue(w.Branch, out var b) ? Ms(b.TipDate) : null;
            var files = new Dictionary<string, ChangedFile>(StringComparer.Ordinal);
            foreach (var f in work.Files) if (PathNorm.Key(key + "/" + f.Path) is { Length: > 0 } k) files.TryAdd(k, f);
            var it = new Item();
            foreach (var (k, (agent, conversation, at)) in _store.GetLastEditors([.. files.Keys]))
            {
                if (Ms(at) is not { } edit) continue;
                // An edit older than the last commit can be in that commit. Then the file must have been written at the time of the edit.
                bool open = head is { } h && edit > h || Ms(files[k].WrittenAt) is { } written && Math.Abs(written - edit) <= Fresh;
                if (open) it.Worked(agent, conversation, 0, 1, edit, edit);
            }
            if (it.Work.Count == 0) return null;
            foreach (var g in it.Work.GroupBy(x => x.Key.Agent))
                it.Lines[(g.Key, "EDIT")] = new(g.Key, false, 0, "EDIT", Name(g.Key) + " was the last agent that edited " + Of(g.Sum(x => x.Value.Edits), files.Count, "changed file") + ".",
                    Time(g.Max(x => x.Value.Last)), g.MaxBy(x => x.Value.Last).Key.Conversation);
            return Finish(it, null, "worktree");
        }

        // ---------- branches ----------

        ItemAttribution? Branch(BranchInfo b)
        {
            var it = new Item();
            string[] names = [b.Name, .. b.FormerNames];
            bool copy = IsCopy(b), exact = b is { CreatedSource: DateSource.Reflog, CreatedAt: not null };
            long? time = TimeOf(b.CreatedAt, b.CreatedSource);
            var w = b.WorktreeId is { Length: > 0 } id ? _worktrees.GetValueOrDefault(id) : null;
            var edits = w is null ? [] : exact && !copy ? w.Edits.Where(e => !IsBefore(e.Last, time)).ToList() : w.Edits;

            if (!IsShared(b.Name))
            {
                var named = names.SelectMany(_commands.NamingBranch).ToList();
                // "git worktree add <path> <start>" can make a branch without a word about its name.
                if (w is not null && time is { } t) named.AddRange(_commands.NamingPath(w.Key).Where(a => a.CanCreate && a.LiteralBranch is null && a.Spans(t)));
                Commands(it, named, time, exact, copy, false);

                foreach (var r in names.SelectMany(n => _registryByBranch[n]))
                    if (r.SourceBranch != r.Branch && !(exact && Ms(r.CreatedAt) is { } listed && time < listed - Fresh)) it.Creator(r.Agent, "E3", 95, "The branch is in " + r.Registry + ".", r.CreatedAt, r.ConversationId);
                foreach (var l in names.SelectMany(n => _links[n]).Where(l => l.Relation == BranchRelation.Created && !(exact && IsBefore(l.At, time))))
                {
                    bool here = _commands.Folders.PlaceOf(l.RepoPathKey) == Place.Here, near = !exact || Ms(l.At) is not { } at || at - time <= NearTime;
                    it.Creator(l.Agent, "E3", !here ? 45 : near ? 95 : 80, "The records of " + Name(l.Agent) + " say that it created a branch with this name" + (here ? "." : ", but not in which repository."), l.At, l.ConversationId);
                }
                foreach (var n in names) if (n.StartsWith("worktree-", StringComparison.Ordinal) && Subagent(n["worktree-".Length..]) is { } sub) it.Creator(AgentIds.Claude, "E3", 95, "The name has the id of a Claude subagent.", b.CreatedAt, sub);

                if (w is not null && !copy) FromWorktree(it, w);
                Names(it, b, false);
                Commits(it, b.Tip, exact && !copy ? time - 5000 : null, true);
                if (b.Ahead > 0 && !it.Lines.Keys.Any(k => k.Code == "E10") && _commits.Reachable(b.Tip).Count == 0 && CommitOwners.AgentOfAuthor(b.TipAuthor) is { } bot)
                    it.Creator(bot, "E10", 60, "The author of the last commit is \"" + b.TipAuthor.Trim() + "\".", b.TipDate);
            }
            else Commits(it, b.Tip, null, false);

            Edits(it, edits, !copy && !IsShared(b.Name) && w is not null && w.BranchBorn != Born.Earlier, "its worktree");
            foreach (var l in names.SelectMany(n => _links[n]))
                if (_commands.Folders.PlaceOf(l.RepoPathKey) == Place.Here && !(exact && !copy && IsBefore(l.At, time)))
                {
                    it.Worked(l.Agent, l.ConversationId, 0, 0, Ms(l.At), Ms(l.At));
                    if (l.Relation == BranchRelation.Wrote)
                        it.Lines.TryAdd((l.Agent, "SESSION"), new(l.Agent, false, 0, "SESSION", "The records of " + Name(l.Agent) + " say that it changed this branch.", l.At, l.ConversationId));
                }
            return Finish(it, exact && !copy ? b.CreatedAt : null, "branch");
        }

        /// <summary>What the worktree of a branch tells about the creator of the branch.</summary>
        static void FromWorktree(Item it, WorktreeFacts w)
        {
            if (w.BranchBorn == Born.Earlier) return; // An existing branch was checked out.
            if (w.BranchBorn == Born.Later)
            {
                foreach (var agent in w.Proofs.Select(p => p.Agent).Append(w.PathAgent).OfType<string>().Distinct())
                    it.Creator(agent, "E4", 65, "The branch was created later in a worktree of " + Name(agent) + ".");
                return;
            }
            // Without the time of the branch it is not certain that both were made together.
            foreach (var p in w.Proofs) it.Creator(p.Agent, "E3", w.BranchBorn == Born.Same ? 95 : 85, p.Text.Replace("this folder", "its folder").Replace("This folder", "Its worktree").Replace("this worktree", "its worktree"), p.At, p.Conversation);
            if (w.PathAgent is { } home) it.Creator(home, "E4", 85, "Its worktree is in the place where " + Name(home) + " keeps its worktrees.");
        }

        /// <summary>Branches that several agents make again and again have no creator.</summary>
        bool IsShared(string name) =>
            name is "main" or "master" or "develop" or "dev" or "deploy" || name.StartsWith("deploy/", StringComparison.Ordinal) || _snapshot.LocalBranches.Contains(name);

        /// <summary>
        /// "git checkout -b x origin/x" copies a branch of the remote. Who ran it did not create the branch, for example a branch of Jules.
        /// </summary>
        static bool IsCopy(BranchInfo b)
        {
            if (b.CreatedFrom is not { } from) return false;
            if (from.StartsWith("refs/remotes/", StringComparison.Ordinal)) from = from[13..];
            int slash = from.IndexOf('/');
            return slash > 0 && (from.AsSpan(slash + 1).SequenceEqual(b.Name) || b.FormerNames.Contains(from[(slash + 1)..]));
        }

        // ---------- evidence ----------

        /// <param name="exact">The time is from the item itself. False: only the time of the worktree of the branch is known.</param>
        void Commands(Item it, List<TimedAction> named, long? time, bool exact, bool copy, bool worktree)
        {
            string noun = worktree ? "worktree" : "branch";
            TimedAction? hit = null, output = null;
            if (time is { } t)
                foreach (var a in named)
                {
                    if (!a.CanCreate || a.Place == Place.Elsewhere) continue;
                    bool spans = a.Spans(t);
                    if (spans && !a.IsLong && (hit is null || a.Place > hit.Place || a.Place == hit.Place && a.Start >= hit.Start)) hit = a;
                    if (a.Row.Confirmed && (spans || !a.IsLong && Ms(a.Row.EndedAt ?? a.Row.StartedAt) - t is >= -5000 and <= NearTime) && (output is null || a.Place > output.Place)) output = a;
                }
            if (hit is not null)
                it.Creator(hit, "E1", copy ? 60 : hit.Place == Place.Here ? 98 : 80, copy ? CopyText(hit) : Ran(hit) + " when git created this " + noun + (hit.Place == Place.Here ? "." : ", but the folder of the command is not known."));
            if (output is not null)
                it.Creator(output, "E2", copy ? 60 : output.Place == Place.Here && !output.IsLong ? 97 : 80, copy ? CopyText(output) : "The answer of git to " + Name(output.Row.Agent) + " names this new " + noun + ".");
            if (hit is not null || output is not null) return;

            if (exact && time is { } born)
            {
                // The command runs in the background or for the whole chat, or its time was not recorded, or it was recorded too late: a command
                // that creates a branch cannot succeed after the branch exists.
                var near = named.Where(a => a.CanCreate && a.Place != Place.Elsewhere && (a.Start is not { } s || a.IsLong && a.Spans(born)
                        || s <= born + 2000 && born - s <= NearTime || a.Row.Succeeded == true && s > born && s - born <= NearTime))
                    .OrderByDescending(a => a.Place).ThenByDescending(a => a.Start ?? 0).FirstOrDefault();
                if (near is not null)
                    it.Creator(near, "E5", copy ? 60 : near.Place == Place.Here ? 80 : 45, copy ? CopyText(near) : Ran(near) + (near.Start is null || near.IsLong ? ", but the time of the command is not exact." : " near the time when git created this " + noun + "."));
                if (near is not null || copy) return;
            }
            else if ((Untimed(named, Place.Here) ?? Untimed(named, Place.Unknown)) is { } first)
            {
                bool here = first.Place == Place.Here;
                it.Creator(first, "E5", here ? 80 : 45, Ran(first) + (here ? ", but git no longer knows when this " + noun + " was created." : ", but the folder of the command is not known."));
                if (first.Row.Confirmed) it.Creator(first, "E2", here ? 80 : 45, "The answer of git to " + Name(first.Row.Agent) + " names a new " + noun + " with this name.");
                return;
            }
            if (time is { } moment && _commands.Unnamed(moment, worktree) is { } script)
                it.Creator(script, script.Place == Place.Here ? "E9" : "E13", script.Place == Place.Here ? 60 : 25,
                    script.Place == Place.Here ? Name(script.Row.Agent) + " ran a command that creates " + Plural(noun) + " in this repository when git created this " + noun + "."
                        : Name(script.Row.Agent) + " ran a command that creates " + Plural(noun) + " at that moment, but maybe in another repository.");
        }

        /// <summary>The first command that made the name after it was deleted the last time. Later commands with the name fail or only reset it.</summary>
        static TimedAction? Untimed(List<TimedAction> named, Place place)
        {
            TimedAction? first = null;
            foreach (var a in named.OrderBy(a => a.Start ?? 0))
            {
                if (a.Row.Succeeded == false) continue;
                if (a.Row.Verb is GitVerb.BranchDelete or GitVerb.WorktreeRemove && a.Place == Place.Here) first = null;
                else if (a.CanCreate && a.Place == place) first ??= a;
            }
            return first;
        }

        /// <param name="together">The names are used for the worktree that was made together with the branch.</param>
        static void Names(Item it, BranchInfo b, bool together)
        {
            string the = together ? "The name of its branch" : "The name";
            foreach (var n in b.FormerNames.Prepend(b.Name))
            {
                if (NameHints.FromBranch(n) is { } agent)
                {
                    // Jules works on the server, so it makes branches but no worktrees.
                    if (together && agent == AgentIds.Jules) continue;
                    var prefix = agent + "/";
                    // A prefix is only a habit, and other tools use it too. The other patterns belong to one tool.
                    if (agent != AgentIds.Jules && n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) it.Creator(agent, "E7", 65, the + " starts with \"" + prefix + "\".");
                    else it.Creator(agent, "E6", 80, the + " has the form that " + Name(agent) + " gives to its branches.");
                }
                else if (n.StartsWith("worktree-", StringComparison.Ordinal)) it.Creator(AgentIds.Claude, "E7", 40, the + " starts with \"worktree-\", as the named worktrees of Claude do.");
            }
        }

        static void Edits(Item it, IReadOnlyList<PathUseRow> rows, bool creator, string where)
        {
            foreach (var e in rows) it.Worked(e.Agent, e.ConversationId, 0, e.Count, Ms(e.First), Ms(e.Last));
            if (!creator || rows.Count == 0) return;
            int all = rows.Sum(e => e.Count);
            var top = rows.GroupBy(e => e.Agent).MaxBy(g => g.Sum(e => e.Count))!;
            int n = top.Sum(e => e.Count);
            if (n * 5 >= all * 4) it.Creator(top.Key, "E8", 65, Name(top.Key) + " made " + Of(n, all, "recorded edit") + " in " + where + ".", top.Max(e => e.Last), top.MaxBy(e => e.Count)!.ConversationId);
        }

        /// <param name="since">Older commits came with the start point of the item. Null = unknown.</param>
        /// <param name="creator">Also collect evidence for the creator.</param>
        void Commits(Item it, string tip, long? since, bool creator)
        {
            var bots = new Dictionary<string, (int N, string Author)>();
            var made = new Dictionary<string, (int N, long Conversation, DateTimeOffset Last)>();
            int own = 0;
            foreach (int i in _commits.Reachable(tip))
            {
                var c = _commits[i];
                bool older = since is { } s && Ms(c.CommittedAt) < s;
                if (older && !creator) continue;
                var bot = CommitOwners.AgentOfAuthor(c.Author);
                var owner = _commits.OwnerOf(i) ?? (bot is null ? null : new CommitOwner(bot, null));
                if (owner is not null) it.Worked(owner.Agent, owner.ConversationId ?? 0, 1, 0, Ms(c.CommittedAt), Ms(c.CommittedAt));
                if (!creator || older) continue;
                own++;
                if (bot is not null) bots[bot] = (bots.GetValueOrDefault(bot).N + 1, c.Author.Trim());
                if (owner is { ConversationId: { } conversation })
                {
                    var m = made.GetValueOrDefault(owner.Agent);
                    made[owner.Agent] = (m.N + 1, m.N == 0 || c.CommittedAt > m.Last ? conversation : m.Conversation, m.N == 0 || c.CommittedAt > m.Last ? c.CommittedAt : m.Last);
                }
            }
            if (bots.Count > 0)
            {
                var (agent, (n, author)) = bots.MaxBy(x => x.Value.N);
                it.Creator(agent, "E10", 60, "The author of " + Of(n, own, "commit") + " is \"" + author + "\".");
            }
            if (made.Count > 0)
            {
                var top = made.MaxBy(x => x.Value.N);
                if (made.Count(x => x.Value.N == top.Value.N) == 1)
                    it.Creator(top.Key, "E12", 40, Name(top.Key) + " made " + Of(top.Value.N, own, "commit") + " on this branch.", top.Value.Last, top.Value.Conversation);
            }
        }

        // ---------- result ----------

        ItemAttribution? Finish(Item it, DateTimeOffset? createdAt, string noun)
        {
            if (it.Lines.Count == 0 && it.Work.Count == 0) return null;
            var workers = new List<Contributor>();
            foreach (var g in it.Work.GroupBy(x => x.Key.Agent))
            {
                int commits = g.Sum(x => x.Value.Commits), edits = g.Sum(x => x.Value.Edits);
                long first = g.Min(x => x.Value.First), last = g.Max(x => x.Value.Last);
                long top = g.Where(x => x.Key.Conversation != 0).OrderByDescending(x => x.Value.Commits * 5 + x.Value.Edits).ThenByDescending(x => x.Value.Last).Select(x => x.Key.Conversation).FirstOrDefault();
                long? conversation = top == 0 ? null : top;
                workers.Add(new(g.Key, commits, edits, first == long.MaxValue ? null : Time(first), last == 0 ? null : Time(last), conversation, Title(conversation)));
                var at = last == 0 ? null : Time(last);
                void Line(string code, string text) => it.Lines.TryAdd((g.Key, code), new(g.Key, false, 0, code, text, at, conversation));
                if (commits > 0 && !it.Lines.ContainsKey((g.Key, "E12"))) Line("COMMIT", Name(g.Key) + " made " + ItemText.Count(commits, "commit") + (noun == "branch" ? " on this branch." : " in this worktree."));
                if (edits > 0 && !it.Lines.ContainsKey((g.Key, "E8"))) Line("EDIT", Name(g.Key) + " made " + ItemText.Count(edits, "edit") + " in " + (noun == "branch" ? "the worktree of this branch." : "this worktree."));
                if (commits + edits == 0) Line("SESSION", Name(g.Key) + " had a session " + (noun == "branch" ? "on this branch." : "in this worktree."));
            }
            var score = Judge(it.Lines.Values.Where(e => e.IsCreatorEvidence).Select(e => (e.Agent, e.Points)));
            AgentClaim Claim((string Agent, int Score) s)
            {
                var lines = it.Lines.Values.Where(e => e.IsCreatorEvidence && e.Agent == s.Agent).OrderByDescending(e => e.Points).ToList();
                var conversation = lines.Select(e => e.ConversationId).FirstOrDefault(c => c is not null);
                return new(s.Agent, LevelOf(s.Score), createdAt ?? lines.FirstOrDefault(e => e.At is not null && e.Code is "E1" or "E2" or "E3" or "E5")?.At, conversation, Title(conversation));
            }
            return new()
            {
                Creator = score.Count > 0 ? Claim(score[0]) : null,
                RunnerUp = score.Count > 1 && score[0].Score - score[1].Score < Disputed ? Claim(score[1]) : null,
                Contributors = [.. workers.OrderByDescending(c => c.Commits + c.Edits).ThenByDescending(c => c.Last)],
                Evidence = [.. it.Lines.Values.OrderByDescending(e => e.IsCreatorEvidence).ThenByDescending(e => e.Points).ThenBy(e => e.Code, StringComparer.Ordinal).ThenBy(e => e.Agent, StringComparer.Ordinal)],
                LastAgentActivity = it.LastActivity == 0 ? null : Time(it.LastActivity)
            };
        }

        string? Title(long? conversation)
        {
            if (conversation is not { } id) return null;
            if (!_titles.TryGetValue(id, out var t)) _titles[id] = t = _store.GetConversationTitle(id);
            return t;
        }

        /// <summary>The main conversation of a Claude subagent, from a name like "agent-0123456789ab".</summary>
        long? Subagent(string name)
        {
            if (SubagentName().Match(name) is not { Success: true } m) return null;
            return _store.FindConversation(AgentIds.Claude, name) ?? _store.FindConversation(AgentIds.Claude, m.Groups[1].Value);
        }

        [GeneratedRegex("^agent-([0-9a-f]{8,})$")] private static partial Regex SubagentName();

        /// <summary>Only times from git itself can be compared with commands. "First seen" is not a creation time.</summary>
        static long? TimeOf(DateTimeOffset? at, DateSource source) => source is DateSource.Reflog or DateSource.WorktreeFolder ? Ms(at) : null;
        static long? Ms(DateTimeOffset? t) => t?.ToUnixTimeMilliseconds();
        static DateTimeOffset? Time(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
        static bool IsBefore(DateTimeOffset? at, long? created) => at is { } a && created is { } c && a.ToUnixTimeMilliseconds() < c - Fresh;
        static string Name(string agent) => AgentIds.DisplayName(agent);
        static string Plural(string noun) => noun == "branch" ? "branches" : "worktrees";
        static string Of(int n, int all, string noun) => n == all ? (all == 1 ? "the only " + noun : "all " + ItemText.Count(all, noun)) : n.ToString("#,0", System.Globalization.CultureInfo.InvariantCulture) + " of the " + ItemText.Count(all, noun);
        static string Ran(TimedAction a) => a.Row.Command.StartsWith("git:", StringComparison.Ordinal) ? Name(a.Row.Agent) + " ran a script that creates a branch with this name" : Name(a.Row.Agent) + " ran \"" + ShortCommand(a.Row.Command) + "\"";
        static string CopyText(TimedAction a) => Ran(a) + ", which made this local copy of a remote branch.";
    }

    /// <summary>
    /// The command without the options before the verb. They hold long paths, and "-c" can hold a header with a password.
    /// </summary>
    internal static string ShortCommand(string command)
    {
        var m = GitVerbPart().Match(command);
        if (!m.Success) m = AnyVerb().Match(command);
        if (!m.Success) return "git";
        var text = Login().Replace(Spaces().Replace(m.Groups["v"].Value, " "), "://").Replace('"', '\'').Trim();
        return ItemText.Cut("git " + text, 120);
    }

    [GeneratedRegex("""^git(?:\.exe)?["']?(?:\s+(?:(?:-C|-c|--git-dir|--work-tree|--namespace)\s+(?:[^\s"']|"[^"]*"|'[^']*')+|--?[\w-]+(?:=\S+)?))*\s+(?<v>\w.*)$""", RegexOptions.Singleline)] private static partial Regex GitVerbPart();
    [GeneratedRegex(@"\b(?<v>(?:worktree|checkout|switch|branch)\b.*)$", RegexOptions.Singleline)] private static partial Regex AnyVerb();
    [GeneratedRegex(@"://[^/@\s]+@")] private static partial Regex Login();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
}
