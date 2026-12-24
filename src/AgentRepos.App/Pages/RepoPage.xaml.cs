namespace AgentRepos.App.Pages;

/// <summary>The columns of the tree for a width of the list. The title row and all rows use the same object, so they are in line.</summary>
/// <param name="Words">False: badges and titles are pictures and numbers. Their words are in the tooltips.</param>
/// <param name="Table">False: there is no room for columns. The badges are in the second line of a row.</param>
public sealed record TreeColumns(bool Words, bool Table, double Gap, GridLength Files, GridLength Commits, GridLength Pushed, GridLength Change)
{
    static readonly TreeColumns Wide = new(true, true, 10, 96, 92, 110, 96), Narrow = new(false, true, 6, 60, 60, 60, 88), Small = new(false, false, 0, 0, 0, 0, 0);
    public static TreeColumns For(double width) => width / Cells.TextScale >= 740 ? Wide : width / Cells.TextScale >= 560 ? Narrow : Small;
    public bool Pictures => !Words;
    /// <summary>Two lines of badges need more height.</summary>
    public double Height => (Table ? 46 : 52) * Cells.TextScale;
    public double LineGap => Table ? 0 : 3;
}

public sealed record TreeGroupRow(string Name, string Count, string Tip, bool Open)
{
    public string Arrow => Open ? "down" : "chevron";
    public override string ToString() => $"{Name}, {Count}, {(Open ? "open" : "closed")}";
}
public sealed class TreeGroupLine(string key, TreeGroupRow r) : Line<TreeGroupRow>(key, r);

/// <param name="Name">For a screen reader.</param>
/// <param name="Item">The key for the dialog. Empty for a folder that git does not list.</param>
public sealed record TreeItemRow(string Name, string Item, string Guides, bool? Open, string? Picture, string? PictureTip, bool HasAgent, string? Agent, ClaimLevel Level, string AgentTip,
    string Title, string Second, string Tip, Marks Marks, Marks Below, Mark Files, Mark Commits, Mark Pushed, string Change, string? ChangeTip, string? Folder, bool Selected, TreeColumns Columns)
{
    public bool HasPicture => Picture is not null;
    public bool HasFolder => Folder is not null;
    public string? FolderTip => Folder is null ? null : "Open folder\n" + Folder;
    public override string ToString() => Name;
}
public sealed class TreeItemLine(string key, TreeItemRow r) : Line<TreeItemRow>(key, r);

public sealed record TreeFileRow(string Item, string Guides, Mark Status, string Path, string Tip, string Change, string? ChangeTip, TreeColumns Columns)
{
    public override string ToString() => Status.Tip is null ? Path : Path + ", " + Status.Tip;
}
public sealed class TreeFileLine(string key, TreeFileRow r) : Line<TreeFileRow>(key, r);

/// <summary>One repository: the tree of its branches and worktrees, its chats and its activity.</summary>
public partial class RepoPage : Screen
{
    readonly LineList _lines = [];
    string _id = "", _part = "tree";
    TreeColumns _columns = TreeColumns.For(double.MaxValue);
    int _read;
    /// <summary>What the next change of the rows does with the scroll position. Without one of them the position stays.</summary>
    bool _toggled, _toTop;
    /// <summary>The page writes into its own field. That is no choice of the user.</summary>
    bool _own;

    public RepoPage()
    {
        InitializeComponent();
        Rows.ItemsSource = _lines;
        Head.BindingContext = _columns;
        Agents.Changed += Filter;
        SizeChanged += (_, _) => Fit();
        // The row of the item in the dialog has another colour.
        Ui.ItemChanged += () => Dispatcher.Later(ReadTree);
    }

    public override VisualElement? SearchField => _part switch { "tree" => Search, "chats" => Chats.SearchField, _ => null };

    protected override void OnOpen()
    {
        if (_id != Route.Id)
        {
            _id = Route.Id;
            _lines.Clear();
            _toTop = true;
            Search.Text = "";
            CopyTrust.Text = "Copy";
            Agents.Selected = new HashSet<string>();
        }
        // The address names the item: from a pop-up, the to-do list or the activity list. Then "tab" is a part of the dialog.
        var item = Route["item"];
        ShowPart(item is null && Route["tab"] is "chats" or "activity" ? Route["tab"]! : "tree");
        if (item is not null) Ui.Open(_id, item, Route["tab"]);
    }

    protected override void OnLeave() { Chats.Close(); Events.Close(); }

    void ShowPart(string part)
    {
        _part = part;
        (TreePart.IsVisible, Chats.IsVisible, EventsPart.IsVisible) = (part == "tree", part == "chats", part == "activity");
        if (part == "chats") Chats.Open(_id, null); else Chats.Close();
        if (part == "activity") Events.Open(_id); else Events.Close();
    }

    public override void Refresh()
    {
        var view = Engine.GetRepo(_id);
        (Gone.IsVisible, Body.IsVisible) = (view is null, view is not null);
        if (view is null) return;
        var s = view.Snapshot;
        SetWithTip(Name, view.Config.DisplayName, view.Config.DisplayName);
        SetWithTip(PathText, s.Path, s.Path);
        Locals.IsVisible = s.LocalBranches.Count > 0;
        LocalsText.Text = string.Join(", ", s.LocalBranches);
        ToolTipProperties.SetText(Locals, "Your local branches: " + LocalsText.Text + "\nWork that is in none of them counts as not merged. Change them in Settings.");
        SetWithTip(Fetch, s.RemoteUrl is not null ? "Last fetch: " + Format.Ago(s.RemoteStateAsOf) : s.State == RepoState.Ok ? "No remote" : "",
            s.RemoteUrl is null ? null : "AgentRepos does not contact the server. 'Pushed' and 'merged' are correct as of the last fetch. 'git fetch --prune' also removes the copies of branches that were deleted on the server.");
        Busy.IsRunning = Busy.IsVisible = Engine.IsScanning(_id);

        int chats = Engine.GetConversationCounts(_id).Where(c => Engine.Settings.Current.IsTracked(c.Key)).Sum(c => c.Value.Count);
        Parts.Items = [new("tree", "Branches and worktrees"), new("chats", "Chats " + Format.Number(chats)), new("activity", "Activity")];
        Parts.Selected = _part;
        if (_part == "chats") Chats.Refresh();
        else if (_part == "activity") Events.Refresh();
        else ShowTree(view);
    }

    static void SetWithTip(Label l, string text, string? tip) { l.Text = text; ToolTipProperties.SetText(l, tip!); }

    // ---------- tree ----------

    void ShowTree(RepoView view)
    {
        var s = view.Snapshot;
        bool data = Format.HasData(s), first = s.State == RepoState.NotScanned;
        Filters.IsVisible = Tree.IsVisible = data;
        Reading.IsVisible = ReadingBusy.IsRunning = first;
        NotMonitored.IsVisible = data && !view.Config.Monitored;
        Problem.IsVisible = !first && (s.State != RepoState.Ok || s.Error is not null);
        ProblemTitle.Text = !data ? "This repository cannot be read." : s.State != RepoState.Ok ? "The last read failed. You see the state from before." : "The last read was not complete.";
        ProblemText.Text = s.State == RepoState.Ok ? s.Error : Reason(s);
        TrustCommand.Text = s.State == RepoState.DubiousOwnership ? GitCommands.Trust(s.Path) : null;
        Trust.IsVisible = TrustCommand.Text is { Length: > 0 };
        Guess.IsVisible = data && s.Branches.Count > 0 && (s.LocalBranchGuessed || s.LocalBranches.Count == 0);
        if (Guess.IsVisible)
        {
            GuessText.Text = s.LocalBranches is [var guess, ..] ? Format.Guessed(guess, view.Config.LocalBranches) : "No local branch was found, so all branches count as not merged. Select yours.";
            string[] names = ["Select a branch", .. s.Branches.OrderBy(b => b.Name.Count(c => c == '/')).ThenByDescending(b => b.TipDate).Select(b => b.Name)];
            // Only with a change, because a new list closes the open one.
            _own = true;
            if (LocalBranch.ItemsSource is not string[] old || !old.SequenceEqual(names)) LocalBranch.ItemsSource = names;
            if (LocalBranch.SelectedIndex != 0) LocalBranch.SelectedIndex = 0;
            _own = false;
        }
        if (data) ReadTree();
    }

    static string? Reason(RepoSnapshot s) => s.State switch
    {
        RepoState.Missing => "The folder does not exist now. It can be on a drive that is not connected.",
        RepoState.NotAGitRepository => "The folder is not a git repository.",
        RepoState.DubiousOwnership => "Another Windows account owns the folder, for example the sandbox account of an agent, so git refuses to read it. When you trust this folder, run this command in a terminal. Then press Refresh.",
        _ => s.Error ?? "Unknown reason."
    };

    async void OnCopyTrust(object? sender, EventArgs e)
    {
        try { await Clipboard.Default.SetTextAsync(TrustCommand.Text); CopyTrust.Text = "Copied"; }
        catch (Exception x) { AppLog.Warn("clipboard", x.Message); } // another program holds the clipboard
    }

    async void ReadTree()
    {
        if (!IsOpen || _part != "tree" || Engine.GetRepo(_id) is not { } view || !Format.HasData(view.Snapshot)) return;
        int read = ++_read;
        bool all = Ui.ShowAllBranches;
        var (id, columns, picked, text, selected) = (_id, _columns, Agents.Selected.ToHashSet(), (Search.Text ?? "").Trim(), Ui.Item is { } i && i.RepoId == _id ? i.ItemKey : null);
        var toggled = Ui.OpenNodes.ToHashSet();
        var (lines, agents, attention, total) = await Task.Run(() =>
        {
            var made = view.Attribution.Values.Where(a => a.Creator is { Level: >= ClaimLevel.Probable }).Select(a => a.Creator!.Agent).ToHashSet();
            var left = Engine.Todo.Where(t => t.Kind == TodoKind.OrphanFolder && t.RepoId == id).ToList();
            made.UnionWith(left.Select(t => t.Attribution.Creator?.Agent).OfType<string>());
            var agents = AgentIds.Trackable.Concat(made.Order()).Distinct().Where(made.Contains).ToList();
            // The picker of one agent is not visible, so it must not hide something.
            if (agents.Count > 1) picked.IntersectWith(agents); else picked.Clear();
            var (rows, attention, total) = TreeRows.Make(BranchTree.Build(view, Engine.GetOpenCommits(id)), left, all, picked, text, k => toggled.Contains(id + "|" + k));
            var titles = ItemText.WorktreeTitles(view.Snapshot);
            List<Line> lines = [.. rows.Select(r => LineOf(r, view, titles, columns, selected))];
            if (lines.Count == 0)
                lines.Add(picked.Count > 0 || text.Length > 0 ? new EmptyLine("Nothing fits the filter", "Change the search text or the agents.")
                    : new EmptyLine("No open work", !view.Config.Monitored ? "The last read found none." : (Engine.CoverageOf([view]) with { Guessed = 0 }).Text ?? (view.Snapshot.LocalBranchGuessed ? "This can be wrong, because the local branch is a guess." : "The branches are merged, and the folders are clean.")));
            return (lines, agents, attention, total);
        });
        if (read != _read) return; // a later read has begun
        Agents.Agents = agents;
        Agents.IsVisible = agents.Count > 1;
        What.Items = [new("open", "Open work " + Format.Number(attention)), new("all", "All " + Format.Number(total))];
        What.Selected = all ? "all" : "open";
        _lines.Set(lines, _toggled);
        // The first row of another content, or the first hit of a search.
        if (_toTop) Rows.ScrollToTop();
        _toggled = _toTop = false;
    }

    static Line LineOf(TreeRow r, RepoView view, IReadOnlyDictionary<string, string> titles, TreeColumns columns, string? selected)
    {
        if (r.Node is not { } n)
        {
            if (r.Left is { } left) return LineOf(r.Id, left, columns);
            var (name, tip) = TreeText.Group(r.Group);
            return new TreeGroupLine(r.Id, new(name, Format.Number(r.Count), tip, r.Open == true));
        }
        if (r.File is { } f)
            return new TreeFileLine(r.Id, new(n.Key, r.Guides, TreeText.Status(f.Status), f.Path, f.Path + (f.WrittenAt is null ? "" : "\nWritten " + Format.Date(f.WrittenAt)), f.WrittenAt is null ? "" : Format.Ago(f.WrittenAt), f.WrittenAt is null ? null : Format.Date(f.WrittenAt), columns));
        if (r.MoreFiles > 0)
            return new TreeFileLine(r.Id, new(n.Key, r.Guides, Mark.None, $"and {ItemText.Count(r.MoreFiles, "more file")}", "Click for the list", "", null, columns));

        var title = TreeText.Title(n, titles);
        var (picture, pictureTip) = TreeText.Picture(n);
        bool own = TreeText.Own(n), words = columns.Words;
        var agent = own ? null : TreeText.Agent(n);
        var marks = TreeText.Marks(n, view.Snapshot);
        var folder = n.Worktree is { Exists: true } or { Missing: WorktreeMissing.NoGitFile } ? n.Worktree.Path : null;
        return new TreeItemLine(r.Id, new(TreeText.Name(n, title, marks, r.Open), n.Key, r.Guides, r.Open, picture, pictureTip, !own, agent, n.Attribution.Creator?.Level ?? ClaimLevel.Certain, TreeText.AgentTip(n.Attribution),
            title, TreeText.Second(n), TreeText.Tip(n, title, view.Snapshot), new(words ? marks : [.. marks.Select(m => m.Short())]), new(columns.Table ? [] : TreeText.Below(n, r.Open)), TreeText.Files(n, r.Open, words), TreeText.Commits(n, words), TreeText.Pushed(n, words),
            n.LastActivity is null ? "" : Format.Ago(n.LastActivity), n.LastActivity is null ? null : Format.Date(n.LastActivity), folder, n.Key == selected, columns));
    }

    static TreeItemLine LineOf(string key, TodoItem left, TreeColumns columns)
    {
        var files = new Mark("unknown", "warning", BadgeKind.Warning, "Git does not list this folder, so its uncommitted files are not known.");
        if (!columns.Words) files = files.Short();
        return new(key, new(left.Title + ", folder that git does not list, " + ItemText.Creator(left.Attribution), "", "", null, null, null, true, left.Attribution.Creator?.Agent, left.Attribution.Creator?.Level ?? ClaimLevel.Certain, TreeText.AgentTip(left.Attribution),
            left.Title, left.Path!, left.Path + "\n" + left.Why + "\nClick to open the folder", new(), new(columns.Table ? [] : [files]), files, Mark.None, Mark.None,
            left.LastActivity is null ? "" : Format.Ago(left.LastActivity), left.LastActivity is null ? null : Format.Date(left.LastActivity), left.Path, false, columns));
    }

    // ---------- actions ----------

    void OnLine(Line l)
    {
        if (l is TreeGroupLine) Toggle(l.Key);
        // A folder that git does not list has no details.
        if (l is TreeItemLine { Data: { Item: "", Folder: { } path } }) _ = Ui.OpenPathAsync(path);
        else if (l is TreeItemLine i) Ui.Open(_id, i.Data.Item);
        if (l is TreeFileLine f) Ui.Open(_id, f.Data.Item, "files");
    }

    void OnLineOpened(Line l, bool open)
    {
        if ((l switch { TreeGroupLine g => g.Data.Open, TreeItemLine i => i.Data.Open, _ => (bool?)null }) == !open) Toggle(l.Key);
    }

    void OnToggle(object? sender, EventArgs e) { if (((BindableObject)sender!).BindingContext is TreeItemLine l) Toggle(l.Key); }

    void Toggle(string key)
    {
        var k = _id + "|" + key;
        if (!Ui.OpenNodes.Remove(k)) Ui.OpenNodes.Add(k);
        _toggled = true;
        ReadTree();
    }

    void OnPart(string part)
    {
        Nav.Replace(new Route("repo/" + Uri.EscapeDataString(_id)).With(("tab", part == "tree" ? null : part)));
        ShowPart(part);
        Refresh();
    }

    void Filter() { _toTop = true; ReadTree(); }
    void OnWhat(string what) { Ui.ShowAllBranches = what == "all"; Filter(); }
    void OnSearch(object? sender, TextChangedEventArgs e) => Filter();
    void OnLocalBranch(object? sender, EventArgs e)
    {
        if (_own || LocalBranch.SelectedIndex <= 0 || LocalBranch.SelectedItem is not string branch) return;
        var id = _id;
        _ = SettingsPage.ChangeAsync(() => Engine.UpdateRepo(id, r => r with { LocalBranches = [branch] }));
    }
    void OnFolder(object? sender, EventArgs e) { if (((BindableObject)sender!).BindingContext is TreeItemLine { Data.Folder: { } path }) _ = Ui.OpenPathAsync(path); }
    void OnOpenFolder(object? sender, EventArgs e) { if (Engine.GetRepo(_id) is { } view) _ = Ui.OpenPathAsync(view.Snapshot.Path); }
    void OnRead(object? sender, EventArgs e) => Engine.Refresh(_id);
    static void OnSettings(object? sender, EventArgs e) => Nav.Go("settings");
    static void OnOverview(object? sender, EventArgs e) => Nav.Go("");

    void Fit()
    {
        double pad = Width < 640 ? 16 : 24;
        Body.Padding = new(pad, 12, pad, pad - 4);
        var columns = TreeColumns.For(Width - 2 * pad);
        if (columns == _columns) return;
        Head.BindingContext = _columns = columns;
        Titles.IsVisible = columns.Table;
        LocalsText.MaximumWidthRequest = columns.Table ? 260 : 110;
        (Search.HorizontalOptions, Search.WidthRequest) = columns.Words ? (LayoutOptions.Start, 300) : (LayoutOptions.Fill, -1);
        // In a small window the words of the buttons are in the tooltips, and what does not fit goes to a second line.
        (Folder.Text, Search.Placeholder) = columns.Table ? ("Open folder", "Find a branch or folder") : (null, "Find");
        Read.Text = columns.Table ? "Refresh" : null;
        Grid.SetColumnSpan(What, columns.Table ? 1 : 3);
        Agents.Margin = columns.Table ? new(10, 0) : new(-6, 0, 10, 0); // the first picture is in line with the text above it
        Place(Agents, 1, 1, 0);
        Place(Search, 2, 1, 1, 2);
        Place(ToSettings, 2, 1, 1);
        Place(LocalBranch, 2, 1, 1);
        ToSettings.Margin = LocalBranch.Margin = new(0, columns.Table ? 0 : 6, 0, 0);
        ReadTree();

        void Place(View v, int column, int smallRow, int smallColumn, int smallSpan = 1)
        {
            Grid.SetRow(v, columns.Table ? 0 : smallRow);
            Grid.SetColumn(v, columns.Table ? column : smallColumn);
            Grid.SetColumnSpan(v, columns.Table ? 1 : smallSpan);
        }
    }
}
