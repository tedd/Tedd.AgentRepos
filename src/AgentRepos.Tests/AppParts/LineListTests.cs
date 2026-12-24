using System.Collections.Specialized;
using AgentRepos.AppParts;

namespace AgentRepos.Tests.AppParts;

public class LineListTests
{
    sealed class Row(string key, string text) : Line<string>(key, text);

    static Line Make(string s) => s.StartsWith('#') ? new HeadingLine(s) : new Row(s[..1], s);
    static List<Line> Make(params string[] rows) => [.. rows.Select(Make)];
    static string Text(LineList l) => string.Join(" ", l.Select(x => x.ToString()));

    [Theory]
    [InlineData("a b c", "a b c", 0)]
    [InlineData("a b c", "b c", 1)]
    [InlineData("a b c", "a x b c", 1)]
    [InlineData("a b c", "a b2 c", 0)]
    [InlineData("a b c", "c a b", 2)] // one line moves: away and in again
    [InlineData("#a a b", "#b a b", 2)]
    [InlineData("", "a b", 2)]
    [InlineData("a b", "", 2)]
    [InlineData("a b c d e", "e d c b a", 8)]
    [InlineData("a b c d", "x d y b", 6)]
    public void Changes_only_what_is_different(string before, string after, int changes)
    {
        var list = new LineList(Make(before.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        int seen = 0;
        list.CollectionChanged += (_, e) => { Assert.NotEqual(NotifyCollectionChangedAction.Reset, e.Action); seen++; };
        list.Set(Make(after.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        Assert.Equal(after, Text(list));
        Assert.Equal(changes, seen);
    }

    [Fact]
    public void Keeps_the_line_and_reports_only_new_data()
    {
        var list = new LineList(Make("a", "b"));
        var (a, b) = (list[0], list[1]);
        var told = new List<string>();
        a.PropertyChanged += (_, e) => told.Add("a " + e.PropertyName);
        b.PropertyChanged += (_, e) => told.Add("b " + e.PropertyName);
        list.Set(Make("a", "b2"));
        Assert.Same(a, list[0]);
        Assert.Same(b, list[1]);
        Assert.Equal(["b Data", "b Name"], told);
    }

    [Fact]
    public void A_line_of_another_type_with_the_same_key_is_another_line()
    {
        var list = new LineList([new Row("x", "x")]);
        list.Set([new Other("x", "x2")]);
        Assert.IsType<Other>(Assert.Single(list));
    }

    sealed class Other(string key, string text) : Line<string>(key, text);

    [Fact]
    public void A_large_change_goes_in_steps_when_the_place_must_stay()
    {
        var list = new LineList(Make("a", "z"));
        int seen = 0;
        list.CollectionChanged += (_, e) => { Assert.Equal(NotifyCollectionChangedAction.Add, e.Action); seen++; };
        list.Set([list[0], .. Enumerable.Range(0, 200).Select(i => new Row("n" + i, "n" + i)), list[1]], keepPlace: true);
        Assert.Equal((202, 200), (list.Count, seen));
    }

    [Fact]
    public void Another_content_causes_one_change()
    {
        var list = new LineList(Enumerable.Range(0, 200).Select(i => new Row("a" + i, "a")));
        var seen = new List<NotifyCollectionChangedAction>();
        list.CollectionChanged += (_, e) => seen.Add(e.Action);
        list.Set([.. Enumerable.Range(0, 300).Select(i => new Row("b" + i, "b"))]);
        Assert.Equal([NotifyCollectionChangedAction.Reset], seen);
        Assert.Equal(300, list.Count);
    }

    [Fact]
    public void Two_lines_with_one_key_are_an_error() => Assert.Contains("a", Assert.Throws<ArgumentException>(() => new LineList().Set(Make("a", "a2"))).Message);
}
