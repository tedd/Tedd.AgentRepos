using System.Globalization;

namespace AgentRepos.Core.Monitoring;

/// <summary>How far the journal of a volume was read. All three numbers must fit, else the USN means nothing.</summary>
internal sealed record JournalPosition(ulong VolumeSerial, ulong JournalId, long Usn)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"1|{VolumeSerial:x}|{JournalId:x}|{Usn}");

    public static JournalPosition? Parse(string? text) =>
        text?.Split('|') is ["1", var v, var j, var u]
        && ulong.TryParse(v, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var volume)
        && ulong.TryParse(j, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var journal)
        && long.TryParse(u, NumberStyles.None, CultureInfo.InvariantCulture, out var usn) ? new(volume, journal, usn) : null;
}
