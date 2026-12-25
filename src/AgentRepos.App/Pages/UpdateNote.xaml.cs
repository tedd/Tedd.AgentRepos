using AgentRepos.Core.Updates;

namespace AgentRepos.App.Pages;

/// <summary>Asks the user what to do with a newer version of the app: now, when the app ends, or not at all.</summary>
public partial class UpdateNote : ContentView
{
    static Updater? Updater => Updates.Updater;

    public UpdateNote()
    {
        InitializeComponent();
        if (Updater is null) return;
        Updater.Changed += () => Dispatcher.Later(Refresh);
        Refresh();
    }

    void Refresh()
    {
        var s = Updater!.State;
        var text = UpdateTexts.Of(s, Updater.Current);
        bool isNew = text is not null && !IsVisible;
        IsVisible = text is not null;
        if (text is null) return;
        Words.Text = text;
        Picture.Name = s.Problem is null ? "info" : "warning";
        Now.IsVisible = s.Step != UpdateStep.Loading || !s.Now;
        Later.IsVisible = s.Step == UpdateStep.Ask || s is { Step: UpdateStep.Loading, Now: true };
        // A screen reader does not find a question that comes without a click.
        if (isNew) SemanticScreenReader.Announce(text);
    }

    static void OnNow(object? sender, EventArgs e) => _ = Updater!.LoadAsync(now: true);
    static void OnLater(object? sender, EventArgs e) => _ = Updater!.LoadAsync(now: false);
    static void OnSkip(object? sender, EventArgs e) => Task.Run(Updater!.Skip);
    static void OnNews(object? sender, EventArgs e) { if (Updater!.State.Release is { } r) Desktop.OpenUrl(r.Page.AbsoluteUri); }
}
