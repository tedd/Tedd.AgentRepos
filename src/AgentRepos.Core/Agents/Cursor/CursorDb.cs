using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace AgentRepos.Core.Agents.Cursor;

/// <summary>
/// All SQL that this app runs on Cursor's database. The file has more than 20 GB, so every statement is a lookup of one key
/// or of one key range on an index. A test checks the query plan of each.
/// </summary>
internal static class CursorSql
{
    /// <summary>Newest first. "recency" is the last update or else the creation, and it has an index.</summary>
    public const string Headers = "SELECT composerId, createdAt, lastUpdatedAt, recency, coalesce(isArchived,0), coalesce(isSubagent,0), value FROM composerHeaders WHERE recency>=$from ORDER BY recency DESC";
    public const string Header = "SELECT composerId, createdAt, lastUpdatedAt, recency, coalesce(isArchived,0), coalesce(isSubagent,0), value FROM composerHeaders WHERE composerId=$key";
    public const string Value = "SELECT value FROM cursorDiskKV WHERE key=$key";
    public const string Range = "SELECT value FROM cursorDiskKV WHERE key>=$from AND key<$to ORDER BY key";
    public const string Keys = "SELECT key FROM cursorDiskKV WHERE key>=$from AND key<$to";
    public const string Item = "SELECT value FROM ItemTable WHERE key=$key";
    public const string Items = "SELECT key, value FROM ItemTable WHERE key>=$from AND key<$to";

    public static readonly string[] All = [Headers, Header, Value, Range, Keys, Item, Items];
}

/// <summary>One entry of Cursor's message list of a chat.</summary>
internal readonly record struct BubbleRef(string Id, int Capability, bool Simulated, DateTimeOffset? At);

/// <summary>The parts of "composerData" that this app needs. The value also has encryption keys, so it is never kept or logged.</summary>
internal sealed class ChatDetail
{
    public List<BubbleRef> Order { get; } = [];
    public string? Model { get; set; }
    public string? Status { get; set; }
    /// <summary>Files that the chat changed, as Cursor keeps them for "undo".</summary>
    public List<string> Files { get; } = [];
}

/// <summary>Prepared lookups on one connection to Cursor's database.</summary>
internal sealed class CursorDb(SqliteConnection db) : IDisposable
{
    public delegate void RowAction(ReadOnlySpan<byte> value);

    readonly Dictionary<string, SqliteCommand> _commands = [];

    SqliteCommand Command(string sql, params ReadOnlySpan<(string Name, object Value)> args)
    {
        if (!_commands.TryGetValue(sql, out var k))
        {
            k = db.CreateCommand();
            k.CommandText = sql;
            foreach (var (n, v) in args) k.Parameters.AddWithValue(n, v);
            return _commands[sql] = k;
        }
        for (int i = 0; i < args.Length; i++) k.Parameters[i].Value = args[i].Value;
        return k;
    }

    public void Dispose() { foreach (var k in _commands.Values) k.Dispose(); }

    /// <summary>The bytes of a text column without a copy. Valid until the next row.</summary>
    static ReadOnlySpan<byte> Bytes(SqliteDataReader r, int column) => raw.sqlite3_column_blob(r.Handle, column);

    public List<ChatHeader> Headers(long fromRecency)
    {
        var l = new List<ChatHeader>();
        using var r = Command(CursorSql.Headers, ("$from", fromRecency)).ExecuteReader();
        while (r.Read()) if (MapHeader(r) is { } h) l.Add(h);
        return l;
    }

    public ChatHeader? Header(string id)
    {
        using var r = Command(CursorSql.Header, ("$key", id)).ExecuteReader();
        return r.Read() ? MapHeader(r) : null;
    }

    static ChatHeader? MapHeader(SqliteDataReader r) => r.IsDBNull(0) || r.IsDBNull(3) ? null
        : ChatHeader.Parse(r.GetString(0), r.IsDBNull(1) ? r.GetInt64(3) : r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.GetInt64(3), r.GetInt64(4) != 0, r.GetInt64(5) != 0, Bytes(r, 6));

    /// <summary>Runs the action on one value. False when the key does not exist or has no value.</summary>
    public bool Value(string key, RowAction action)
    {
        using var r = Command(CursorSql.Value, ("$key", key)).ExecuteReader();
        if (!r.Read() || r.IsDBNull(0)) return false;
        action(Bytes(r, 0));
        return true;
    }

    public string? Item(string key)
    {
        using var r = Command(CursorSql.Item, ("$key", key)).ExecuteReader();
        return r.Read() && !r.IsDBNull(0) ? r.GetString(0) : null;
    }

    /// <param name="prefix">Must end with ':'. The next character in ASCII is ';', which closes the range.</param>
    public List<(string Key, string Value)> Items(string prefix)
    {
        var l = new List<(string, string)>();
        using var r = Command(CursorSql.Items, ("$from", prefix), ("$to", prefix[..^1] + ";")).ExecuteReader();
        while (r.Read()) if (!r.IsDBNull(1)) l.Add((r.GetString(0), r.GetString(1)));
        return l;
    }

    /// <summary>Message order in the newer format: numbered rows with some hundred entries each.</summary>
    public List<BubbleRef> ChunkedOrder(string id)
    {
        var l = new List<BubbleRef>();
        using var r = Command(CursorSql.Range, ("$from", "composerConvHeaders:" + id + ":"), ("$to", "composerConvHeaders:" + id + ";")).ExecuteReader();
        while (r.Read())
        {
            if (r.IsDBNull(0)) continue;
            try { var j = new Utf8JsonReader(Bytes(r, 0)); if (j.Read()) ReadRefs(ref j, l); }
            catch (Exception e) when (CursorJson.IsDamage(e)) { }
        }
        return l;
    }

    public ChatDetail Detail(string id)
    {
        var d = new ChatDetail();
        Value("composerData:" + id, v =>
        {
            try { ReadDetail(v, d); }
            catch (Exception e) when (CursorJson.IsDamage(e)) { }
        });
        return d;
    }

    static void ReadDetail(ReadOnlySpan<byte> v, ChatDetail d)
    {
        var j = new Utf8JsonReader(v);
        if (!j.Read() || j.TokenType != JsonTokenType.StartObject) return;
        while (CursorJson.NextProperty(ref j))
        {
            if (j.ValueTextEquals("fullConversationHeadersOnly"u8)) { j.Read(); ReadRefs(ref j, d.Order); }
            else if (j.ValueTextEquals("status"u8)) { j.Read(); d.Status = CursorJson.Text(ref j); j.Skip(); }
            else if (j.ValueTextEquals("originalFileStates"u8) || j.ValueTextEquals("codeBlockData"u8))
            {
                j.Read();
                if (j.TokenType != JsonTokenType.StartObject) { j.Skip(); continue; }
                while (CursorJson.NextProperty(ref j)) { if (j.GetString() is { Length: > 0 } f) d.Files.Add(f); j.Read(); j.Skip(); }
            }
            else if (j.ValueTextEquals("modelConfig"u8))
            {
                j.Read();
                if (j.TokenType != JsonTokenType.StartObject) { j.Skip(); continue; }
                while (CursorJson.NextProperty(ref j))
                {
                    bool name = j.ValueTextEquals("modelName"u8);
                    j.Read();
                    if (name) d.Model = CursorJson.Text(ref j);
                    j.Skip();
                }
            }
            else j.Skip();
        }
    }

    static void ReadRefs(ref Utf8JsonReader j, List<BubbleRef> to)
    {
        if (j.TokenType != JsonTokenType.StartArray) { j.Skip(); return; }
        while (j.Read() && j.TokenType != JsonTokenType.EndArray)
        {
            if (j.TokenType != JsonTokenType.StartObject) { j.Skip(); continue; }
            string? id = null; int cap = 0; bool simulated = false; DateTimeOffset? at = null;
            while (CursorJson.NextProperty(ref j))
            {
                if (j.ValueTextEquals("bubbleId"u8)) { j.Read(); id = CursorJson.Text(ref j); j.Skip(); }
                else if (j.ValueTextEquals("createdAt"u8)) { j.Read(); at = CursorJson.Time(ref j); j.Skip(); }
                else if (j.ValueTextEquals("grouping"u8))
                {
                    j.Read();
                    if (j.TokenType != JsonTokenType.StartObject) { j.Skip(); continue; }
                    while (CursorJson.NextProperty(ref j))
                    {
                        if (j.ValueTextEquals("capabilityType"u8)) { j.Read(); cap = (int)CursorJson.Long(ref j); }
                        else if (j.ValueTextEquals("isSimulatedMsg"u8)) { j.Read(); simulated = j.TokenType == JsonTokenType.True; }
                        else j.Read();
                        j.Skip();
                    }
                }
                else j.Skip();
            }
            if (!string.IsNullOrEmpty(id)) to.Add(new(id, cap, simulated, at));
        }
    }

    /// <summary>Ids of all stored messages of a chat. Reads only the index.</summary>
    public List<string> BubbleIds(string id)
    {
        var l = new List<string>();
        string prefix = "bubbleId:" + id + ":";
        using var r = Command(CursorSql.Keys, ("$from", prefix), ("$to", "bubbleId:" + id + ";")).ExecuteReader();
        while (r.Read()) l.Add(r.GetString(0)[prefix.Length..]);
        return l;
    }
}
