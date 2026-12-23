namespace AgentRepos.App.Pages;

/// <summary>
/// One page of the window. It is made at its first use and stays, so that filters and scroll positions stay too.
/// Only the open page reads the engine: <see cref="Refresh"/> comes when the page opens, when data changed, and each minute for texts such as "5 min ago".
/// </summary>
public abstract class Screen : ContentView
{
    protected static TrackerEngine Engine => MauiProgram.Engine!;
    protected static UiState Ui => MauiProgram.Ui!;

    /// <summary>The address with which the page was opened.</summary>
    protected Route Route { get; private set; } = Route.Home;
    public bool IsOpen { get; private set; }
    /// <summary>Ctrl+F goes to this field.</summary>
    public virtual VisualElement? SearchField => null;

    public void Open(Route route)
    {
        Route = route;
        IsOpen = IsVisible = true;
        OnOpen();
        Refresh();
    }

    public void Leave()
    {
        IsOpen = IsVisible = false;
        OnLeave();
    }

    /// <summary>Takes the values of <see cref="Route"/>. <see cref="Refresh"/> comes after it.</summary>
    protected virtual void OnOpen() { }
    protected virtual void OnLeave() { }
    /// <summary>Reads the engine and puts the result into the controls. On the thread of the window, so read files and the index in a task.</summary>
    public abstract void Refresh();
}
