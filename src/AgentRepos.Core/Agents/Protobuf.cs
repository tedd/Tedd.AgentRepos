using System.Buffers.Binary;
using System.Text;

namespace AgentRepos.Core.Agents;

/// <summary>Allocation-free reader over protobuf wire format. One instance walks one message.</summary>
public ref struct Pb
{
    private ReadOnlySpan<byte> _b;
    public int Field { get; private set; }
    public int Wire { get; private set; }
    public ulong Varint { get; private set; }            // wire 0; also raw bits of wire 1 and 5
    public ReadOnlySpan<byte> Bytes { get; private set; } // wire 2: string, bytes or nested message

    public Pb(ReadOnlySpan<byte> message) { _b = message; }

    /// <summary>Moves to the next field. False at the end or when the data is malformed.</summary>
    public bool Next()
    {
        if (_b.IsEmpty || !TryVarint(out ulong key)) return false;
        Field = (int)(key >> 3); Wire = (int)(key & 7);
        if (Field == 0) return false;
        switch (Wire)
        {
            case 0: if (!TryVarint(out ulong v)) return false; Varint = v; return true;
            case 1: if (_b.Length < 8) return false; Varint = BinaryPrimitives.ReadUInt64LittleEndian(_b); _b = _b[8..]; return true;
            case 5: if (_b.Length < 4) return false; Varint = BinaryPrimitives.ReadUInt32LittleEndian(_b); _b = _b[4..]; return true;
            case 2:
                if (!TryVarint(out ulong n) || n > (ulong)_b.Length) return false;
                Bytes = _b[..(int)n]; _b = _b[(int)n..]; return true;
            default: return false; // groups (3, 4) are never used here
        }
    }

    private bool TryVarint(out ulong value)
    {
        value = 0;
        for (int i = 0, shift = 0; i < _b.Length && shift < 64; i++, shift += 7)
        {
            value |= (ulong)(_b[i] & 0x7F) << shift;
            if (_b[i] < 0x80) { _b = _b[(i + 1)..]; return true; }
        }
        return false;
    }

    /// <summary>First length-delimited value at a field path, or empty.</summary>
    public static ReadOnlySpan<byte> Get(ReadOnlySpan<byte> msg, params ReadOnlySpan<int> path)
    {
        foreach (int f in path)
        {
            var r = new Pb(msg); bool hit = false;
            while (r.Next()) if (r.Field == f && r.Wire == 2) { msg = r.Bytes; hit = true; break; }
            if (!hit) return default;
        }
        return msg;
    }
    public static string Str(ReadOnlySpan<byte> msg, params ReadOnlySpan<int> path) => Encoding.UTF8.GetString(Get(msg, path));
    public static ulong Num(ReadOnlySpan<byte> msg, int field)
    {
        var r = new Pb(msg);
        while (r.Next()) if (r.Field == field && r.Wire == 0) return r.Varint;
        return 0;
    }
    /// <summary>google.protobuf.Timestamp: 1 = seconds, 2 = nanos, UTC.</summary>
    public static DateTimeOffset? Time(ReadOnlySpan<byte> ts)
    {
        if (ts.IsEmpty) return null;
        long s = (long)Num(ts, 1);
        return s is <= 0 or > 250_000_000_000 ? null : DateTimeOffset.FromUnixTimeSeconds(s).AddTicks((long)Num(ts, 2) / 100);
    }
}
