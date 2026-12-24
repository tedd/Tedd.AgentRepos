using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace AgentRepos.AppParts;

/// <summary>One line of a list. The list keeps the line and changes only its data, so focus and scroll position stay.</summary>
public abstract class Line(string key) : INotifyPropertyChanged
{
    /// <summary>Unique in the list, and the same after each read.</summary>
    public string Key => key;
    /// <summary>For a screen reader.</summary>
    public string Name => ToString()!;
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise(string name) => PropertyChanged?.Invoke(this, new(name));
    /// <summary>Takes the data of a new line with the same key. False when it is another type of line.</summary>
    internal abstract bool Take(Line other);
}

/// <param name="data">A record with all texts of the line. Equal data causes no work. Its ToString is the name of the line for a screen reader.</param>
public abstract class Line<T>(string key, T data) : Line(key) where T : notnull
{
    public T Data { get; private set; } = data;

    internal override bool Take(Line other)
    {
        if (other.GetType() != GetType()) return false;
        var next = ((Line<T>)other).Data;
        if (Data.Equals(next)) return true;
        Data = next;
        Raise(nameof(Data));
        Raise(nameof(Name));
        return true;
    }

    public override string ToString() => Data.ToString() ?? "";
}

/// <summary>A title between the rows.</summary>
public sealed class HeadingLine(string text) : Line<string>("heading:" + text, text);
public sealed record EmptyText(string Title, string Text) { public override string ToString() => Title + ". " + Text; }
/// <summary>The only line of an empty list: what is missing and what the user can do.</summary>
public sealed class EmptyLine(string title, string text) : Line<EmptyText>("empty", new(title, text));
/// <summary>The last line: a click on it reads more.</summary>
public sealed class MoreLine(string text) : Line<string>("more", text);

/// <summary>The lines of a list control. <see cref="Set"/> changes only what is different.</summary>
public sealed class LineList : ObservableCollection<Line>
{
    /// <summary>With more differences than this the control makes its rows new. That is quicker, and it is another content then.</summary>
    const int MaxSteps = 60;

    public LineList() { }
    public LineList(IEnumerable<Line> lines) : base(lines) { }

    /// <param name="keepPlace">Also a large change goes in steps. That is slower, but the rows on the screen stay in their place: for a node that the user opens or closes.</param>
    public void Set(IReadOnlyList<Line> next, bool keepPlace = false)
    {
        var wanted = new Dictionary<string, Line>(next.Count);
        foreach (var l in next) wanted.TryAdd(l.Key, l);
        if (wanted.Count != next.Count) throw new ArgumentException("Two lines have the same key: " + next.GroupBy(l => l.Key).First(g => g.Count() > 1).Key);

        // A line of another type is another line.
        bool Stays(Line l) => wanted.TryGetValue(l.Key, out var w) && w.GetType() == l.GetType();
        var stay = Items.Where(Stays).ToList();
        var there = stay.ToDictionary(l => l.Key);
        int steps = Count - stay.Count + next.Count - stay.Count, at = 0;
        foreach (var l in next) if (there.ContainsKey(l.Key) && stay[at++].Key != l.Key) steps++;

        if (steps > MaxSteps && !keepPlace)
        {
            Items.Clear();
            foreach (var l in next) Items.Add(l);
            OnPropertyChanged(new(nameof(Count)));
            OnPropertyChanged(new("Item[]"));
            OnCollectionChanged(new(NotifyCollectionChangedAction.Reset));
            return;
        }

        for (int i = Count - 1; i >= 0; i--) if (!Stays(this[i])) RemoveAt(i);
        for (int i = 0; i < next.Count; i++)
        {
            if (i < Count && this[i].Key == next[i].Key) { this[i].Take(next[i]); continue; }
            if (there.TryGetValue(next[i].Key, out var old))
            {
                RemoveAt(IndexOf(old));
                old.Take(next[i]);
                Insert(i, old);
            }
            else Insert(i, next[i]);
        }
    }
}
