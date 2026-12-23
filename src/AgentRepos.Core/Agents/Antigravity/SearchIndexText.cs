using System.Text;
using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Antigravity;

/// <summary>
/// Antigravity's own search index holds the full text of the messages. It is the only readable source for conversations
/// in the older encrypted format. It has no times.
/// </summary>
static class SearchIndexText
{
    /// <summary>Reads the text of all wanted conversations in one pass, because the index has no key on the conversation id.</summary>
    public static Dictionary<string, List<MessageUpsert>> Read(string summaryDb, HashSet<string> ids, CancellationToken ct) => ForeignDb.Read(summaryDb, db =>
    {
        var found = new Dictionary<string, List<MessageUpsert>>(StringComparer.OrdinalIgnoreCase);
        if (!ForeignDb.HasTable(db, "conversations_fts")) return found;
        using var k = db.CreateCommand();
        // chunk_index -1 is a row with the title only.
        k.CommandText = "SELECT conversation_id, user_step_byte_offsets, user_body, agent_step_byte_offsets, agent_body FROM conversations_fts WHERE chunk_index >= 0";
        using var r = k.ExecuteReader();
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (r.IsDBNull(0) || !ids.TryGetValue(r.GetString(0), out var id)) continue;
            if (!found.TryGetValue(id, out var l)) found[id] = l = [];
            for (int i = 0; i < 2; i++)
                foreach (var (step, text) in Slice(Text(1 + 2 * i), Text(2 + 2 * i)))
                    l.Add(new(id, "s" + step, step, i == 0 ? MessageRole.User : MessageRole.Assistant, text, null));
        }
        return found;

        ReadOnlySpan<byte> Text(int i) => SQLitePCL.raw.sqlite3_column_blob(r.Handle, i);
    });

    /// <param name="offsets">JSON: [[step, offset], ...]. The offsets count UTF-8 bytes, not characters.</param>
    internal static List<(int Step, string Text)> Slice(ReadOnlySpan<byte> offsets, ReadOnlySpan<byte> body)
    {
        var l = new List<(int, string)>();
        if (offsets.IsEmpty || body.IsEmpty) return l;
        var starts = new List<(int Step, int At)>();
        try
        {
            var r = new Utf8JsonReader(offsets);
            while (r.Read())
                if (r.TokenType == JsonTokenType.StartArray && r.CurrentDepth == 1 && r.Read() && r.TryGetInt32(out int step) && r.Read() && r.TryGetInt32(out int at)) starts.Add((step, at));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return l; }
        for (int i = 0; i < starts.Count; i++)
        {
            int from = starts[i].At, to = i + 1 < starts.Count ? starts[i + 1].At : body.Length;
            if (from < 0 || to > body.Length || from >= to) continue;
            if (Encoding.UTF8.GetString(body[from..to]).Trim() is { Length: > 0 } text) l.Add((starts[i].Step, text));
        }
        return l;
    }
}
