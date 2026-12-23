using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace AgentRepos.Core.Agents.Antigravity;

/// <summary>Token records have only the number of the model. Its name is in the records of the model calls (gen_metadata), but not in all of them.</summary>
sealed class ModelNames
{
    // Some of these records hold the whole prompt, up to 60 MB.
    const string Select = "SELECT data FROM gen_metadata WHERE length(data) < 300000 ORDER BY idx DESC LIMIT 300";
    readonly ConcurrentDictionary<int, string> _labels = new(), _ids = new();

    /// <summary>"Gemini 4 Example (High)", else the id of the model, else null.</summary>
    public string? this[int number] => _labels.GetValueOrDefault(number) ?? _ids.GetValueOrDefault(number);

    /// <summary>Reads the newest record, and more only while a wanted number has no name.</summary>
    public void Learn(SqliteConnection db, IReadOnlyCollection<int> wanted)
    {
        if (wanted.Count == 0 || !ForeignDb.HasTable(db, "gen_metadata")) return;
        using var k = db.CreateCommand();
        k.CommandText = Select;
        using var r = k.ExecuteReader();
        while (r.Read())
        {
            if (!r.IsDBNull(0)) Add(r.GetFieldValue<byte[]>(0));
            if (wanted.All(n => this[n] is not null)) return;
        }
    }

    void Add(ReadOnlySpan<byte> data)
    {
        var call = new Pb(Pb.Get(data, 1));
        int number = 0;
        string? id = null, label = null;
        while (call.Next())
        {
            if (call is { Field: 3, Wire: 0 }) number = (int)call.Varint;
            else if (call is { Field: 19, Wire: 2 }) id = System.Text.Encoding.UTF8.GetString(call.Bytes);
            else if (call is { Field: 21, Wire: 2 }) label = System.Text.Encoding.UTF8.GetString(call.Bytes);
        }
        if (number == 0) return;
        if (!string.IsNullOrWhiteSpace(label)) _labels.TryAdd(number, label.Trim());
        if (!string.IsNullOrWhiteSpace(id)) _ids.TryAdd(number, id.Trim());
    }

    public string Save() => string.Join('\n', _labels.OrderBy(x => x.Key).Select(x => $"{x.Key}\tL\t{x.Value}").Concat(_ids.OrderBy(x => x.Key).Select(x => $"{x.Key}\tI\t{x.Value}")));

    public void Load(string? state)
    {
        foreach (var line in state?.Split('\n') ?? [])
            if (line.Split('\t') is [var n, var kind, var name] && int.TryParse(n, out var number)) (kind == "L" ? _labels : _ids).TryAdd(number, name);
    }
}
