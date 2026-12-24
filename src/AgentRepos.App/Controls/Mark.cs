namespace AgentRepos.AppParts;

/// <summary>Plain and Strong have no field: only words, in a quiet colour or in the colour of normal text.</summary>
public enum BadgeKind { Info, Critical, Warning, Good, Plain, Strong }

/// <summary>What a <see cref="Badge"/> shows, without a type of MAUI.</summary>
public sealed record Mark(string Text, string? Icon = null, BadgeKind Kind = BadgeKind.Info, string? Tip = null)
{
    public static readonly Mark None = new("", Kind: BadgeKind.Plain);

    /// <summary>For little room: only the picture. The words go into the tooltip. A mark without a picture keeps its words.</summary>
    public Mark Short() => Icon is null ? this : Short("");
    public Mark Short(string text) => this with { Text = text, Tip = Tip is null ? Text : Text + "\n" + Tip };
}

/// <summary>Some marks. Two lists with the same marks are equal, so a row without news causes no work.</summary>
public sealed class Marks(params IReadOnlyList<Mark> items) : IEquatable<Marks>
{
    public IReadOnlyList<Mark> Items => items;
    public bool Equals(Marks? other) => other is not null && items.SequenceEqual(other.Items);
    public override bool Equals(object? other) => Equals(other as Marks);
    public override int GetHashCode() => items.Count == 0 ? 0 : items[0].GetHashCode();
}
