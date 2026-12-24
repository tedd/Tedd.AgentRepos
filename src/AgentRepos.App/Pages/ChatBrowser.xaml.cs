namespace AgentRepos.App.Pages;

/// <param name="Facts">In a narrow list the time is at the start of the facts, and <paramref name="When"/> is empty.</param>
public sealed record ChatRow(long Id, string Agent, string Title, string When, string Facts, bool Selected) { public override string ToString() => Title + ", " + AgentIds.DisplayName(Agent) + ", " + Facts + (Selected ? ", open" : ""); }
public sealed class ChatLine(ChatRow r) : Line<ChatRow>("c" + r.Id, r);

/// <param name="Repo">Empty if all hits are in one repository.</param>
public sealed record HitRow(long Chat, long Message, string Agent, string Title, string When, string Repo, string Snippet, bool Selected)
{
    public bool HasRepo => Repo.Length > 0;
    public override string ToString() => Title + ", " + AgentIds.DisplayName(Agent) + ", " + (HasRepo ? Repo + ", " : "") + Snippet.Replace(SearchHit.HitStart + "", "").Replace(SearchHit.HitEnd + "", "") + (Selected ? ", open" : "");
}
public sealed class HitLine(HitRow r) : Line<HitRow>("h" + r.Message, r);

/// <summary>The chats of all agents with a search: for all repositories, or for one.</summary>
public partial class ChatBrowser : ContentView
{
    const int MaxHits = 200, MaxTitles = 20, FirstRows = 500, MoreRows = 1000;
    /// <summary>Below this width there is room for the list or for the chat, not for both.</summary>
    const double TwoPanes = 520;
    static readonly TimeSpan TypingEnds = TimeSpan.FromMilliseconds(220), BetweenReads = TimeSpan.FromSeconds(3);
    static readonly IReadOnlyDictionary<long, string> NoRepos = new Dictionary<long, string>();
    static TrackerEngine Engine => MauiProgram.Engine!;
    static UiState Ui => MauiProgram.Ui!;

    readonly LineList _lines = [];
    string? _repoId, _repo;
    List<string> _repoIds = [];
    IReadOnlyList<ConversationRow> _rows = [];
    IReadOnlyList<SearchHit> _hits = [];
    /// <summary>Chats whose title has the words, but no hit in their text.</summary>
    IReadOnlyList<ConversationRow> _titles = [];
    IReadOnlyDictionary<long, string> _repoOfRow = NoRepos, _repoOfHit = NoRepos;
    int _limit = FirstRows, _loads;
    bool _open, _own, _busy, _loaded, _waits, _chatInFront;
    double _width;
    long _seen = -1;
    string _read = "";
    DateTime _lastRead;
    CancellationTokenSource _typing = new();

    /// <summary>The user or the program opened a chat.</summary>
    public event Action<long>? ChatOpened;

    public VisualElement? SearchField => Search;

    public ChatBrowser()
    {
        InitializeComponent();
        Rows.ItemsSource = _lines;
        Agents.Changed += OnFilter;
        SetupMessages();
        SetPlaceholder();
        SizeChanged += (_, _) => { if (Width > 0 && Width != _width) { _width = Width; Arrange(); } };
    }

    /// <param name="repoId">Null for all repositories.</param>
    /// <param name="chat">The chat to show, or null for the last one.</param>
    public void Open(string? repoId, long? chat)
    {
        _open = true;
        if (repoId != _repoId)
        {
            _repoId = repoId;
            Forget();
        }
        if (chat is { } id && id != _chat?.Id) { _chatInFront = true; Arrange(); _ = OpenChatAsync(id, null); }
        else if (_chat is not null && _tools != Ui.ShowTools) _ = OpenChatAsync(_chat.Id, _hit);
        else ShowMessages();
        Refresh();
    }

    public void Close() => _open = false;

    /// <summary>The filters and the chat belong to another repository.</summary>
    void Forget()
    {
        _own = true;
        Search.Text = "";
        _own = false;
        Agents.Selected = new HashSet<string>();
        _typing.Cancel();
        _rows = []; _hits = []; _titles = [];
        _limit = FirstRows;
        _busy = _loaded = _chatInFront = false;
        _read = "";
        _lines.Clear();
        ShowChat(null, 0, 0, [], null);
        SetPlaceholder();
        Arrange();
    }

    void SetPlaceholder() => Search.Placeholder = _repoId is null ? "Search the text of all chats" : "Search the chats of this repository";

    // ---------- list ----------

    static List<string> Tracked => [.. AgentIds.Trackable.Where(Engine.TrackedAgents.Contains)];
    bool Searching => (Search.Text ?? "").Trim().Length > 1;
    ConversationFilter Filter => new(_repoId ?? _repo, Agents.Selected.Count > 0 ? [.. Agents.Selected] : Tracked);

    public void Refresh()
    {
        if (!_open || !Desktop.IsVisible) return;
        ShowFilters();
        if (_read != KeyOfFilter()) { _ = LoadAsync(); return; }
        ShowList(); // the times
        if (Engine.Index.Version == _seen || _waits) return;
        // New messages come all the time while an agent works. The list is read again at most every 3 seconds.
        var wait = _lastRead + BetweenReads - DateTime.UtcNow;
        if (wait <= TimeSpan.Zero) { _ = ReadNewAsync(); return; }
        _waits = true;
        Dispatcher.DispatchDelayed(wait, () => Safe.Run(() => { _waits = false; Refresh(); }));
    }

    async Task ReadNewAsync() { await LoadAsync(); await FollowAsync(); }

    void ShowFilters()
    {
        Agents.Agents = Tracked;
        Repos.IsVisible = _repoId is null;
        var repos = Engine.Settings.Current.Repos.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        List<string> names = ["All repositories", .. repos.Select(r => r.DisplayName)];
        _repoIds = [.. repos.Select(r => r.Id)];
        int now = _repo is null ? 0 : _repoIds.IndexOf(_repo) + 1; // 0 also for a repository that is gone
        if (now == 0) _repo = null;
        _own = true;
        if (Repos.ItemsSource is not List<string> old || !old.SequenceEqual(names)) Repos.ItemsSource = names;
        if (Repos.SelectedIndex != now) Repos.SelectedIndex = now;
        _own = false;
    }

    string KeyOfFilter() => Filter is var f ? f.RepoId + "|" + string.Join(",", f.Agents!) + "|" + _limit : "";

    async Task LoadAsync()
    {
        _seen = Engine.Index.Version;
        _lastRead = DateTime.UtcNow;
        _read = KeyOfFilter();
        var f = Filter;
        int n = _limit, mine = ++_loads;
        var (rows, repos) = await Task.Run(() => { var r = Engine.Index.GetConversations(f, 0, n); return (r, ReposOf(f, r.Select(x => x.Id))); });
        // The filter can change during the read. The last call wins.
        if (mine != _loads) return;
        (_rows, _repoOfRow) = (rows, repos);
        _loaded = true;
        ShowList();
        if (_opens == _opensAtForget && rows.Count > 0) await OpenChatAsync(rows[0].Id, null);
    }

    /// <summary>With one repository in the filter its name in each row tells nothing.</summary>
    static IReadOnlyDictionary<long, string> ReposOf(ConversationFilter f, IEnumerable<long> chats) => f.RepoId is null ? Engine.Index.GetMainRepos([.. chats]) : NoRepos;

    void ShowList()
    {
        var names = _repoId is null ? Engine.Settings.Current.Repos.ToDictionary(r => r.Id, r => r.DisplayName) : [];
        string Repo(IReadOnlyDictionary<long, string> of, long chat) => of.TryGetValue(chat, out var id) ? names.GetValueOrDefault(id, "") : "";
        bool slim = Panes.ColumnDefinitions is [{ Width.Value: < 250 }, _];
        (string When, string Before) Times(DateTimeOffset? at) => slim ? ("", Format.Ago(at) + ", ") : (Format.Ago(at), "");
        var next = new List<Line>();
        void AddChat(ConversationRow c, IReadOnlyDictionary<long, string> of)
        {
            var t = Times(c.LastActiveAt);
            var repo = Repo(of, c.Id);
            next.Add(new ChatLine(new(c.Id, c.Agent, c.Title ?? "Chat without a title", t.When,
                t.Before + (repo.Length > 0 ? repo + " · " : "") + ItemText.Count(c.UserMessages + c.AssistantMessages, "message") + (c.Branch is null ? "" : " · " + c.Branch) + (c.Archived ? " · archived" : ""), c.Id == _chat?.Id)));
        }
        Status.IsVisible = Searching && (_busy || _hits.Count + _titles.Count > 0);
        if (Searching)
        {
            Status.Text = _busy ? "Searching" : _hits.Count >= MaxHits ? $"The newest {MaxHits} hits" : ItemText.Count(_hits.Count + _titles.Count, "hit");
            foreach (var c in _titles) AddChat(c, _repoOfHit);
            foreach (var h in _hits)
            {
                var t = Times(h.At);
                next.Add(new HitLine(new(h.ConversationId, h.MessageId, h.Agent, h.Title ?? "Chat without a title", t.When, Repo(_repoOfHit, h.ConversationId), t.Before + (h.Role == MessageRole.User ? "You: " : "") + h.Snippet.ReplaceLineEndings(" "), h.MessageId == _hit)));
            }
            if (!_busy && _hits.Count + _titles.Count == 0) next.Add(new EmptyLine("No chat has these words", "All words must be in one message, or in the title of the chat. Put words in quotation marks to find an exact phrase."));
        }
        else
        {
            foreach (var c in _rows) AddChat(c, _repoOfRow);
            if (_loaded && _rows.Count == 0) next.Add(new EmptyLine("No chats", Engine.Agents.Any(a => a.Syncing) ? "The chats are still read." : "No agent worked here, or the agent is off in Settings."));
            if (_rows.Count >= _limit) next.Add(new MoreLine("Show older chats"));
        }
        _lines.Set(next);
    }

    void OnLine(Line l)
    {
        if (l is MoreLine) { _ = MoreAsync(); return; }
        if (l is ChatLine c) _ = PickAsync(c.Data.Id, null);
        if (l is HitLine h) _ = PickAsync(h.Data.Chat, h.Data.Message);
    }

    async Task MoreAsync()
    {
        int last = _lines.Count - 2;
        _limit += MoreRows;
        await LoadAsync();
        // So many new lines make the list new, and it is at its start then.
        if (last > 0 && last < _lines.Count) Rows.ShowLine(last, ScrollToPosition.End);
    }

    Task PickAsync(long chat, long? message)
    {
        _chatInFront = true;
        Arrange();
        return OpenChatAsync(chat, message);
    }

    void OnFilter() { _ = LoadAsync(); if (Searching) _ = SearchAsync(TimeSpan.Zero); }

    void OnRepo(object? sender, EventArgs e)
    {
        if (_own) return;
        _repo = Repos.SelectedIndex > 0 ? _repoIds[Repos.SelectedIndex - 1] : null;
        OnFilter();
    }

    // ---------- search ----------

    void OnText(object? sender, TextChangedEventArgs e) { if (!_own) _ = SearchAsync(TypingEnds); }
    void OnSearch(object? sender, EventArgs e) => _ = SearchAsync(TimeSpan.Zero);

    /// <summary>A new search stops the one before it, also in the index.</summary>
    async Task SearchAsync(TimeSpan wait)
    {
        _typing.Cancel();
        var mine = _typing = new();
        // With a narrow window the hits are behind the chat.
        _chatInFront = false;
        Arrange();
        if (!Searching)
        {
            _hits = [];
            _titles = [];
            _busy = false;
            SetWords(null);
            ShowList();
            return;
        }
        _busy = true;
        ShowList();
        try
        {
            if (wait > TimeSpan.Zero) await Task.Delay(wait, mine.Token);
            var f = Filter;
            var t = Search.Text;
            var (hits, titles, repos) = await Task.Run(() =>
            {
                var h = Engine.Index.Search(t, f, MaxHits, ct: mine.Token);
                var found = h.Select(x => x.ConversationId).ToHashSet();
                var c = Engine.Index.GetConversations(f, 0, MaxTitles, t.Replace("\"", "").Trim()).Where(x => !found.Contains(x.Id)).ToList();
                return (h, c, ReposOf(f, found.Concat(c.Select(x => x.Id))));
            }, mine.Token);
            if (mine != _typing) return;
            (_hits, _titles, _repoOfHit) = (hits, titles, repos);
        }
        catch (OperationCanceledException) { }
        finally { if (mine == _typing) _busy = false; }
        if (mine != _typing) return;
        ShowList();
        Rows.ScrollToTop();
        SetWords(_hit);
    }

    /// <summary>What the search takes as words. It does not use a part without a letter or digit, for example "-".</summary>
    string WordsOfSearch => !Searching ? "" : string.Join(' ', Search.Text.Replace('"', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Any(char.IsLetterOrDigit)));

    // ---------- room ----------

    void Arrange()
    {
        bool two = _width >= TwoPanes, repos = _repoId is null;
        double list = Math.Clamp(Math.Round(_width * 0.34), 200, 380);
        if (two != Panes.ColumnDefinitions is [_, _] || two && Panes.ColumnDefinitions[0].Width.Value != list)
        {
            Panes.ColumnDefinitions = two ? [new(list), new(GridLength.Star)] : [new(GridLength.Star)];
            Grid.SetColumn(ChatPane, two ? 1 : 0);
            ShowList();
        }
        BackPart.IsVisible = !two;
        // In a small chat the title needs all of its row.
        bool small = (two ? _width - list - Panes.ColumnSpacing : _width) < 480;
        Grid.SetRow(Tools, small ? 1 : 0);
        Grid.SetColumn(Tools, small ? 0 : 3);
        Grid.SetColumnSpan(Tools, small ? 5 : 1);
        ListPane.IsVisible = two || !_chatInFront;
        ChatPane.IsVisible = two || _chatInFront;
        Dispatcher.Later(ShowMessages); // after the layout

        // One row, or the search above the other filters.
        double others = 10 + 134 + (repos ? 10 + 200 : 0);
        bool row = _width >= others + 200;
        Search.WidthRequest = Math.Clamp(row ? _width - others : _width, 150, 460);
        Grid.SetColumnSpan(Search, row ? 1 : 3);
        Grid.SetRow(Agents, row ? 0 : 1);
        Grid.SetRow(Repos, row ? 0 : 1);
        Grid.SetColumn(Agents, row ? 1 : 0);
        Grid.SetColumn(Repos, row ? 2 : 1);
        Filters.ColumnDefinitions = row ? [new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Auto)] : [new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Star)];
        Filters.RowSpacing = row ? 0 : 8;
    }

    void OnBack(object? sender, EventArgs e) { _chatInFront = false; Arrange(); }
}
