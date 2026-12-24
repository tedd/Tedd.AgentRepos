namespace AgentRepos.App.Pages;

public partial class TodoPage : Screen
{
    readonly LineList _lines = [];
    /// <summary>Keys of the groups and of the lines of folders that are open.</summary>
    readonly HashSet<string> _open = [TodoList.KeyOf(Urgency.AtRisk), TodoList.KeyOf(Urgency.NotMerged)];
    readonly HashSet<string> _marking = [];
    TodoFilter _filter = new();
    TodoList? _shown;
    List<string> _repoNames = [];
    /// <summary>The page writes into its own fields. That is no choice of the user.</summary>
    bool _own;

    public TodoPage()
    {
        InitializeComponent();
        Rows.ItemsSource = _lines;
        KindBox.ItemsSource = TodoFilter.Kinds.Select(k => k.Text).ToList();
        AgentBox.Changed += () => Use(_filter with { Agents = AgentBox.Selected.ToHashSet() });
        RepoBox.Closed += (_, _) => Refresh();
    }

    public override VisualElement? SearchField => Search;

    protected override void OnOpen()
    {
        Take(TodoFilter.From(Route));
        _own = true;
        KindBox.SelectedIndex = Array.FindIndex(TodoFilter.Kinds, k => k.Key == _filter.Kind);
        Search.Text = _filter.Text;
        ClosedBox.IsChecked = _filter.Closed;
        _own = false;
    }

    /// <summary>Another filter gives another list, which begins at its start. "Back" with the same filter keeps the place.</summary>
    void Take(TodoFilter filter)
    {
        if (filter.PutInto(Route.Home).Text != _filter.PutInto(Route.Home).Text) Rows.ScrollToTop();
        _filter = filter;
    }

    void Use(TodoFilter filter)
    {
        if (_own) return;
        Take(filter);
        Nav.Replace(filter.PutInto(Nav.Current));
        Refresh();
    }

    void OnRepo(object? sender, EventArgs e) => Use(_filter with { Repo = RepoBox.SelectedIndex > 0 ? _repoNames[RepoBox.SelectedIndex - 1] : "" });
    void OnKind(object? sender, EventArgs e) => Use(_filter with { Kind = KindBox.SelectedIndex < 0 ? "" : TodoFilter.Kinds[KindBox.SelectedIndex].Key });
    void OnText(object? sender, TextChangedEventArgs e) => Use(_filter with { Text = e.NewTextValue ?? "" });
    void OnClosed(object? sender, bool on) => Use(_filter with { Closed = on });

    public override void Refresh()
    {
        _shown = TodoList.Of(Engine.Todo, _filter, _open, _marking, Ui.Coverage);
        _own = true;
        ShowRepos(_shown.Repos);
        AgentBox.Agents = _shown.Agents;
        if (!AgentBox.Selected.SetEquals(_filter.Agents)) AgentBox.Selected = _filter.Agents;
        _own = false;
        ClosedBox.Text = "Show done and snoozed" + (_shown.Hidden > 0 && !_filter.Closed ? $" ({Format.Number(_shown.Hidden)})" : "");
        // An empty list says it in its own text.
        var gap = _shown.Items.Count > 0 ? Ui.Gap : null;
        NoteText.Text = gap + " There can be more work than this list shows.";
        Note.IsVisible = gap is not null;
        _lines.Set(_shown.Lines);
    }

    /// <summary>A new list of choices closes the open box, so it waits for the user.</summary>
    void ShowRepos(List<(string Name, int Count)> repos)
    {
        if (RepoBox.IsOpen) return;
        _repoNames = [.. repos.Select(r => r.Name)];
        var texts = repos.Select(r => $"{r.Name} ({Format.Number(r.Count)})").Prepend("All repositories").ToList();
        if (RepoBox.ItemsSource is not List<string> old || !old.SequenceEqual(texts)) RepoBox.ItemsSource = texts;
        RepoBox.SelectedIndex = _filter.Repo.Length == 0 ? 0 : repos.FindIndex(r => r.Name == _filter.Repo) + 1;
    }

    void OnLine(Line l)
    {
        if (l is TodoGroupLine or TodoFoldersLine)
        {
            bool opens = !_open.Remove(l.Key);
            if (opens) _open.Add(l.Key);
            Refresh();
            // At the lower end of the window the user would see no effect.
            if (opens) Rows.ShowLine(_lines.ToList().FindIndex(x => x.Key == l.Key) + 1);
        }
        if (l is not TodoLine || !_shown!.Items.TryGetValue(l.Key, out var items)) return;
        var t = items[0];
        // A folder that no repository lists has no details. Its content is all that there is.
        if (t.Kind != TodoKind.OrphanFolder) Ui.Open(t.RepoId, t.ItemKey);
        else if (t.Path is not null) _ = Ui.OpenPathAsync(t.Path);
    }

    void OnFolder(object? sender, EventArgs e) { if (((BindableObject)sender!).BindingContext is TodoLine { Data.Folder: { } path }) _ = Ui.OpenPathAsync(path); }
    void OnLater(object? sender, EventArgs e) => Mark(sender, TodoState.Snoozed);
    void OnDone(object? sender, EventArgs e) => Mark(sender, TodoState.Done);
    void OnOpenAgain(object? sender, EventArgs e) => Mark(sender, TodoState.Open);

    /// <summary>Not on the thread of the window: the index can be busy with the chats for seconds.</summary>
    async void Mark(object? sender, TodoState state)
    {
        if (((BindableObject)sender!).BindingContext is not Line l || !_shown!.Items.TryGetValue(l.Key, out var items)) return;
        await LeaveButtonAsync(l, items);
        foreach (var t in items) _marking.Add(t.Key);
        Refresh();
        try { await Engine.MarkTodoAsync(items, state, state == TodoState.Snoozed ? DateTimeOffset.Now.AddDays(7) : null); }
        catch (Exception e) { AppLog.Error("todo", e); }
        foreach (var t in items) _marking.Remove(t.Key);
        Refresh();
    }

    /// <summary>The button goes away, often together with its row. First the keyboard goes to the row that takes its place, else Windows puts it at the start of the window.</summary>
    Task LeaveButtonAsync(Line line, List<TodoItem> items)
    {
        if (_filter.Closed) return Rows.FocusLineAsync(line);
        var gone = items.Select(t => t.Key).Append(line.Key).ToHashSet();
        int at = _lines.IndexOf(line);
        var after = _lines.Skip(at).FirstOrDefault(l => !gone.Contains(l.Key));
        var before = _lines.Take(at).LastOrDefault();
        if ((after is null or TodoGroupLine && before is not (null or TodoGroupLine) ? before : after) is { } next) return Rows.FocusLineAsync(next);
        ClosedBox.Focus();
        return Task.CompletedTask;
    }
}
