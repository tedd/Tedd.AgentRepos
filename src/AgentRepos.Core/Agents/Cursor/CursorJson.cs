using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgentRepos.Core.Agents.Cursor;

/// <summary>Small helpers over <see cref="Utf8JsonReader"/>. Nothing here throws for a value of an unexpected type.</summary>
internal static class CursorJson
{
    const ulong HashSeed = 14695981039346656037, HashPrime = 1099511628211;

    /// <summary>Text of the current string token, else null.</summary>
    public static string? Text(ref Utf8JsonReader r)
    {
        if (r.TokenType != JsonTokenType.String) return null;
        try { return r.GetString(); }
        // JavaScript writes half of a surrogate pair when it cuts a text in an emoji. GetString refuses the whole text then.
        catch (InvalidOperationException) { return Lenient(r.ValueSpan); }
    }

    public static long Long(ref Utf8JsonReader r, long other = 0) =>
        r.TokenType != JsonTokenType.Number ? other : r.TryGetInt64(out var v) ? v : r.TryGetDouble(out var d) && Math.Abs(d) < 1e18 ? (long)d : other;

    /// <summary>An ISO text or Unix milliseconds. Null when the value is neither.</summary>
    public static DateTimeOffset? Time(ref Utf8JsonReader r) => r.TokenType switch
    {
        JsonTokenType.Number => Time(Long(ref r)),
        JsonTokenType.String when DateTimeOffset.TryParse(Text(ref r), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) => t.ToUniversalTime(),
        _ => null
    };

    /// <summary>Unix milliseconds. Values outside the years 2001 to 2099 are not times.</summary>
    public static DateTimeOffset? Time(long ms) => ms is > 978_307_200_000 and < 4_102_444_800_000 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

    /// <summary>Moves to the next property name. False at the end of the object.</summary>
    public static bool NextProperty(ref Utf8JsonReader r) => r.Read() && r.TokenType == JsonTokenType.PropertyName;

    /// <summary>The content of a JSON string token (with its quotes) as UTF-8. Uses <paramref name="buffer"/> only when the text has escapes.</summary>
    public static ReadOnlySpan<byte> Unescape(ReadOnlySpan<byte> token, ref byte[] buffer)
    {
        var r = new Utf8JsonReader(token);
        if (!r.Read() || r.TokenType != JsonTokenType.String) return default;
        if (!r.ValueIsEscaped) return r.ValueSpan;
        if (buffer.Length < r.ValueSpan.Length) buffer = new byte[Math.Max(r.ValueSpan.Length, 4096) * 5L / 4];
        return buffer.AsSpan(0, r.CopyString(buffer));
    }

    static string Lenient(ReadOnlySpan<byte> raw)
    {
        const char backslash = (char)92, replacement = (char)0xFFFD;
        var s = Encoding.UTF8.GetString(raw);
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != backslash || i + 1 >= s.Length) { sb.Append(s[i]); continue; }
            char e = s[++i];
            if (e == 'u' && i + 4 < s.Length + 1 && ushort.TryParse(s.AsSpan(i + 1, Math.Min(4, s.Length - i - 1)), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var u)) { sb.Append((char)u); i += 4; }
            else sb.Append(e switch { 'n' => '\n', 't' => '\t', 'r' => '\r', 'b' => '\b', 'f' => '\f', _ => e });
        }
        for (int i = 0; i < sb.Length; i++)
        {
            if (char.IsHighSurrogate(sb[i]) && i + 1 < sb.Length && char.IsLowSurrogate(sb[i + 1])) i++;
            else if (char.IsSurrogate(sb[i])) sb[i] = replacement;
        }
        return sb.ToString();
    }

    public static bool IsDamage(Exception e) => e is JsonException or InvalidOperationException or FormatException or ArgumentException or OverflowException;

    /// <summary>FNV-1a, 64 bit, stable between runs. Pass the last result to continue a hash.</summary>
    public static ulong Hash(ReadOnlySpan<byte> s, ulong h = HashSeed)
    {
        foreach (byte b in s) h = (h ^ b) * HashPrime;
        return h;
    }

    public static ulong Hash(string s, ulong h = HashSeed)
    {
        foreach (char c in s) { h = (h ^ (byte)c) * HashPrime; h = (h ^ (byte)(c >> 8)) * HashPrime; }
        return (h ^ 0xFF) * HashPrime;
    }
}
