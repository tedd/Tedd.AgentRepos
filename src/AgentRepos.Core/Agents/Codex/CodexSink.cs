using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Codex;

/// <summary>
/// Collects the records of one read. Uses of a path are summed here, because a thread runs thousands of commands in one folder.
/// A read can be repeated after a lock, so its records reach the batch only when it is complete.
/// </summary>
internal sealed class CodexSink
{
    readonly Dictionary<(string Source, string Path, PathUse Use), (long? First, long? Last, int Count)> _paths = [];
    public ImportBatch Batch { get; private set; } = new();
    public int Count => Batch.Count + _paths.Count;

    public void Message(string source, string key, long seq, MessageRole role, string text, long? atMs) =>
        Batch.Messages.Add(new(source, key, seq, role, text, Time(atMs)));

    public void Touch(string source, string? path, PathUse use, long? atMs)
    {
        if (string.IsNullOrEmpty(path)) return;
        var k = (source, path, use);
        _paths[k] = _paths.TryGetValue(k, out var v)
            ? (v.First is { } f && atMs is { } a ? Math.Min(f, a) : v.First ?? atMs, v.Last is { } l && atMs is { } b ? Math.Max(l, b) : v.Last ?? atMs, v.Count + 1)
            : (atMs, atMs, 1);
    }

    /// <summary>Moves everything to the batch. The sink is empty after it.</summary>
    public void MoveTo(ImportBatch b)
    {
        b.ResetConversations.UnionWith(Batch.ResetConversations);
        b.Conversations.AddRange(Batch.Conversations);
        b.Messages.AddRange(Batch.Messages);
        b.Usage.AddRange(Batch.Usage);
        b.GitActions.AddRange(Batch.GitActions);
        b.Commits.AddRange(Batch.Commits);
        b.BranchLinks.AddRange(Batch.BranchLinks);
        foreach (var ((source, path, use), (first, last, count)) in _paths) b.Paths.Add(new(source, path, use, Time(first), Time(last), count));
        _paths.Clear();
        Batch = new();
    }

    /// <summary>Null for a value that is not a time of this century.</summary>
    public static DateTimeOffset? Time(long? ms) => ms is > 946_684_800_000 and < 4_102_444_800_000 ? DateTimeOffset.FromUnixTimeMilliseconds(ms.Value) : null;
}
