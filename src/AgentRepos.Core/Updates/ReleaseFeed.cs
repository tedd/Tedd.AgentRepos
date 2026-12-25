using System.Text.Json;

namespace AgentRepos.Core.Updates;

/// <param name="Checksum">A small text file: the SHA-256 of <paramref name="Setup"/>, then its name.</param>
/// <param name="Page">The page that tells what is new.</param>
public sealed record Release(Version Version, Uri Setup, Uri Checksum, Uri Page);

/// <summary>Reads the answer of GitHub to "what is the latest release".</summary>
public static class ReleaseFeed
{
    public const string SetupName = "AgentRepos-Setup-win-x64.exe";
    public static readonly Uri GitHub = new("https://api.github.com/repos/tedd/Tedd.AgentRepos/releases/latest");
    const string Downloads = "/tedd/Tedd.AgentRepos/releases/download/";

    /// <summary>Null when the release is a draft or a preview, has no setup program, or has files at an address that is not the one of this project.</summary>
    /// <param name="feed">The address of the answer. Tests use a server of their own, and then the files must be on the same server.</param>
    /// <exception cref="JsonException">The text is not such an answer.</exception>
    public static Release? Parse(string json, Uri feed)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object) throw new JsonException("Not a release.");
        if (Flag(r, "draft") || Flag(r, "prerelease") || VersionOf(Text(r, "tag_name")) is not { } version) return null;
        Uri? File(string name) => !r.TryGetProperty("assets", out var all) || all.ValueKind != JsonValueKind.Array ? null
            : all.EnumerateArray().Where(a => Text(a, "name") == name).Select(a => Trusted(Text(a, "browser_download_url"), feed, Downloads)).FirstOrDefault();
        return File(SetupName) is { } setup && File(SetupName + ".sha256") is { } sum && Trusted(Text(r, "html_url"), feed, "/tedd/Tedd.AgentRepos/") is { } page ? new(version, setup, sum, page) : null;
    }

    /// <summary>"v1.2.3" or "1.2.3". Null for all other texts.</summary>
    public static Version? VersionOf(string? tag) =>
        Version.TryParse(tag?.TrimStart('v'), out var v) && v is { Build: >= 0, Revision: < 0 } ? v : null;

    /// <summary>Null when the text has no SHA-256 at its start.</summary>
    public static byte[]? HashOf(string text) =>
        text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is { Length: 64 } h && h.All(char.IsAsciiHexDigit) ? Convert.FromHexString(h) : null;

    static Uri? Trusted(string? address, Uri feed, string path)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var u)) return null;
        return feed == GitHub ? u is { Scheme: "https", Host: "github.com", IsDefaultPort: true } && u.AbsolutePath.StartsWith(path, StringComparison.OrdinalIgnoreCase) ? u : null
            : u.GetLeftPart(UriPartial.Authority) == feed.GetLeftPart(UriPartial.Authority) ? u : null;
    }

    static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
