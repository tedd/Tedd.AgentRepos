using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Claude;

/// <summary>
/// The index, and beside it path, size and time of each transcript that was read. A sync after one new line looks here and then
/// reads one cursor. All cursors together have many megabytes of reader state.
/// </summary>
sealed class KnownTranscripts : IAgentIndex
{
    public readonly record struct Entry(string Path, long Size, long WriteTicks);

    readonly Dictionary<string, Entry> _byId = new(StringComparer.OrdinalIgnoreCase);
    readonly string _root;

    public IAgentIndex Index { get; }

    public KnownTranscripts(IAgentIndex index, string projects)
    {
        Index = index; _root = projects + Path.DirectorySeparatorChar;
        foreach (var c in index.GetCursors(_root).Values) Note(c);
    }

    /// <summary>Null when the conversation was never read.</summary>
    public Entry? Find(string sourceId) { lock (_byId) return _byId.TryGetValue(sourceId, out var e) ? e : null; }

    public FileCursor? GetCursor(string path) => Index.GetCursor(path);
    public IReadOnlyDictionary<string, FileCursor> GetCursors(string pathPrefix) => Index.GetCursors(pathPrefix);
    public string? GetState(string key) => Index.GetState(key);

    public void Commit(ImportBatch batch)
    {
        Index.Commit(batch);
        lock (_byId) foreach (var c in batch.Cursors) if (c.Path.StartsWith(_root, StringComparison.OrdinalIgnoreCase)) Note(c);
    }

    void Note(FileCursor c)
    {
        var id = Path.GetFileNameWithoutExtension(c.Path);
        if (c.FileId.Length > 0) _byId[id] = new(c.Path, c.Size, c.LastWriteUtcTicks);
        // The file was moved, and this cursor does not count any more.
        else if (_byId.TryGetValue(id, out var e) && e.Path == c.Path) _byId.Remove(id);
    }
}
