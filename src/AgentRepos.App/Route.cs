namespace AgentRepos.AppParts;

/// <summary>The address of a page, for example "repo/ab12?item=branch:x". Pop-ups, the command line and the pages use the same form.</summary>
public sealed class Route
{
    public string Text { get; }
    /// <summary>First part: "" (overview), "todo", "repo", "chats", "activity" or "settings".</summary>
    public string Page { get; }
    /// <summary>Second part, or "".</summary>
    public string Id { get; }
    readonly Dictionary<string, string> _query = [];

    public static Route Home { get; } = new("");

    public Route(string text)
    {
        Text = text = text.TrimStart('/');
        int q = text.IndexOf('?');
        var path = q < 0 ? text : text[..q];
        int s = path.IndexOf('/');
        (Page, Id) = s < 0 ? (path, "") : (path[..s], Uri.UnescapeDataString(path[(s + 1)..]));
        if (q < 0) return;
        foreach (var part in text[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int e = part.IndexOf('=');
            if (e > 0) _query[Uri.UnescapeDataString(part[..e])] = Uri.UnescapeDataString(part[(e + 1)..]);
        }
    }

    /// <summary>A value after the question mark, or null.</summary>
    public string? this[string name] => _query.GetValueOrDefault(name);

    /// <summary>The same address with other values. Null takes a value away.</summary>
    public Route With(params (string Name, string? Value)[] changes)
    {
        var q = new Dictionary<string, string>(_query);
        foreach (var (n, v) in changes) if (string.IsNullOrEmpty(v)) q.Remove(n); else q[n] = v;
        var path = Id.Length == 0 ? Page : Page + "/" + Uri.EscapeDataString(Id);
        return new(q.Count == 0 ? path : path + "?" + string.Join("&", q.Select(x => Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Value))));
    }

    public override string ToString() => Text;
}
