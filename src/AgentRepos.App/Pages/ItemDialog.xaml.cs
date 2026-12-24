namespace AgentRepos.App.Pages;

/// <summary>Everything about one branch, worktree, stash or snapshot. The window shows it above the page.</summary>
public partial class ItemDialog : ContentView
{
    static TrackerEngine Engine => MauiProgram.Engine!;
    static UiState Ui => MauiProgram.Ui!;

    readonly LineList _notes = [], _facts = [], _commands = [];
    LineList _rows = [];
    UiState.ItemRef? _item;
    /// <summary>The state of the repository from which the last read began.</summary>
    RepoView? _repo;
    ItemDetails? _details;
    EmptyText? _missing;
    string _part = ItemLines.Summary;
    /// <summary>The part whose lines are in the list now.</summary>
    string? _listed;
    string? _copied, _openProblem;
    CancellationTokenSource _load = new();

    public ItemDialog()
    {
        InitializeComponent();
        BindableLayout.SetItemsSource(Notes, _notes);
        BindableLayout.SetItemsSource(Facts, _facts);
        BindableLayout.SetItemsSource(Commands, _commands);
    }

    public void Show(UiState.ItemRef item)
    {
        _item = item;
        (_details, _missing, _listed, _copied, _openProblem) = (null, null, null, null, null);
        _part = item.Tab ?? ItemLines.Summary;
        Busy.IsRunning = Busy.IsVisible = false;
        _ = Summary.ScrollToAsync(0, 0, false);
        Load();
        Paint();
    }

    /// <summary>Data changed, or a minute passed. Reads again only when the repository has a new state, or when a read of it was not at its end the last time.</summary>
    public void Refresh()
    {
        if (_item is null) return;
        if (!ReferenceEquals(Engine.GetRepo(_item.RepoId), _repo) || _details is { Reading: true } && !Engine.IsScanning(_item.RepoId)) Load();
        Paint();
    }

    async void Load()
    {
        _ = _load.CancelAsync();
        var token = (_load = new()).Token;
        var item = _item!;
        var repo = _repo = Engine.GetRepo(item.RepoId);
        // git gives the commits and the index gives the chats, so this can need some time.
        var read = Task.Run(() => Engine.GetDetailsAsync(item.RepoId, item.ItemKey, token), token);
        try
        {
            // Most reads end before the eye sees an empty dialog.
            if (_details is null && _missing is null && await Task.WhenAny(read, Task.Delay(300, token)) != read && !token.IsCancellationRequested) Busy.IsRunning = Busy.IsVisible = true;
            var details = await read;
            if (token.IsCancellationRequested) return; // a later read has begun
            _details = details;
            _missing = details is null ? ItemLines.WhyMissing(repo) : null;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e)
        {
            AppLog.Error("details", e);
            if (token.IsCancellationRequested) return;
            (_details, _missing) = (null, new("The item cannot be read.", e.Message));
        }
        Paint();
    }

    void Paint()
    {
        var d = _details;
        var name = Engine.GetRepo(_item!.RepoId)?.Config.DisplayName;
        Title.Text = d is null ? ItemLines.TitleOf(_item.ItemKey) : ItemLines.TitleOf(d);
        Kind.Text = d is null ? name : name + " · " + ItemLines.KindOf(d);
        Maker.IsVisible = d is not null && ItemLines.HasMaker(d);
        if (Maker.IsVisible)
        {
            Maker.Agent = d!.Attribution.Creator?.Agent ?? d.Attribution.Contributors.FirstOrDefault()?.Agent;
            Maker.Level = d.Attribution.Creator?.Level ?? ClaimLevel.Possible;
            ToolTipProperties.SetText(Maker, ItemText.CreatorTooltip(d.Attribution));
        }

        var parts = ItemLines.Parts(d);
        // The content of the open part can be gone, for example when an agent removes the worktree.
        bool gone = d is not null && parts.All(p => p.Key != _part);
        if (gone) _part = ItemLines.Summary;
        if (!Parts.Items.Select(i => (i.Key, i.Text)).SequenceEqual(parts)) Parts.Items = [.. parts.Select(p => new TabItem(p.Key, p.Text))];
        Parts.Selected = _part;
        if (gone) Parts.Focus();

        if (d is not null || _missing is not null) Busy.IsRunning = Busy.IsVisible = false;
        Missing.IsVisible = _missing is not null;
        Parts.IsVisible = _missing is null;
        (MissingTitle.Text, MissingText.Text) = (_missing?.Title, _missing?.Text);
        Summary.IsVisible = d is not null && _part == ItemLines.Summary;
        ListPart.IsVisible = d is not null && _part != ItemLines.Summary;
        if (Summary.IsVisible)
        {
            _notes.Set(ItemLines.Notes(d!));
            Notes.IsVisible = _notes.Count > 0;
            _facts.Set(ItemLines.Facts(d!, _copied, _openProblem));
            _commands.Set(ItemLines.CommandsOf(d!, _copied));
            CommandPart.IsVisible = _commands.Count > 0;
        }
        if (ListPart.IsVisible)
        {
            var (intro, rows) = ItemLines.RowsOf(d!, _part);
            Intro.Text = intro;
            Intro.IsVisible = intro is not null;
            // Another part is another list, so that it starts at the top.
            if (_listed == _part) _rows.Set(rows);
            else Rows.ItemsSource = _rows = [.. rows];
            _listed = _part;
        }
    }

    void OnPart(string part) { _part = part; Paint(); }

    // ---------- actions ----------

    static void OnClose(object? sender, EventArgs e) => Ui.CloseItem();

    static void OpenChat(long id)
    {
        Ui.CloseItem();
        Nav.Go("chats?chat=" + id);
    }

    static void OnRow(Line l) { if (l is ChatLine c) OpenChat(c.Data.Id); }

    static void OnChat(object? sender, EventArgs e)
    {
        if (((BindableObject)sender!).BindingContext is FactLine f) OpenChat(f.Data.ChatId);
        else if (((BindableObject)sender!).BindingContext is EvidenceTextLine { Data.ChatId: { } id }) OpenChat(id);
    }

    void OnFirst(object? sender, EventArgs e) => Do((((BindableObject)sender!).BindingContext as FactLine)?.Data.First);
    void OnSecond(object? sender, EventArgs e) => Do((((BindableObject)sender!).BindingContext as FactLine)?.Data.Second);
    void OnCopyCommand(object? sender, EventArgs e) { if (((BindableObject)sender!).BindingContext is CommandLine { Data.Text: { } text }) Copy(text); }

    void Do(FactButton? b)
    {
        switch (b?.Action)
        {
            case FactAction.MakeLocal: MakeLocal(b.Value); break;
            case FactAction.OpenFolder: OpenFolder(b.Value); break;
            case FactAction.Copy: Copy(b.Value); break;
            case FactAction.OpenWeb: Desktop.OpenUrl(b.Value); break;
        }
    }

    /// <summary>The first local branch is the one with which all work is compared.</summary>
    async void MakeLocal(string branch)
    {
        if (_details is not { } d) return;
        if (!await Window!.Page!.DisplayAlertAsync("Use " + branch + " as your local branch?", "Work that is in this branch does not count as open any more, also when " + (d.Repo.Snapshot.LocalBranches.FirstOrDefault() ?? "your main branch") + " does not have it. You can change this in Settings.", "Use it", "Cancel")) return;
        var now = d.Repo.Snapshot.LocalBranches;
        _ = SettingsPage.ChangeAsync(() => Engine.UpdateRepo(d.Repo.Config.Id, r => r with { LocalBranches = [branch, .. now.Where(n => n != branch)] }));
    }

    async void OpenFolder(string path)
    {
        var item = _item;
        var problem = await UiState.OpenProblemAsync(path);
        if (!ReferenceEquals(item, _item)) return;
        _openProblem = problem;
        Paint();
    }

    async void Copy(string text)
    {
        try { await Clipboard.Default.SetTextAsync(text); }
        // Another program can hold the clipboard. The button then does not say "Copied".
        catch (Exception e) { AppLog.Warn("clipboard", e.Message); return; }
        _copied = text;
        Paint();
    }
}
