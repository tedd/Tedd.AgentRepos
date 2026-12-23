using AgentRepos.Core;
using AgentRepos.Core.Engine;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace AgentRepos.App.Components;

/// <summary>A component that renders again when the engine has new data.</summary>
public abstract class LiveComponent : ComponentBase, IDisposable
{
    [Inject] protected UiState Ui { get; set; } = null!;
    [Inject] protected TrackerEngine Engine { get; set; } = null!;
    [Inject] protected NavigationManager Nav { get; set; } = null!;
    [Inject] protected IJSRuntime Js { get; set; } = null!;
    protected bool Disposed { get; private set; }

    protected override void OnInitialized() => Ui.Changed += OnUiChanged;

    void OnUiChanged() => _ = InvokeAsync(() => { if (!Disposed) { OnData(); StateHasChanged(); } });

    /// <summary>Called before a render that new data caused.</summary>
    protected virtual void OnData() { }

    /// <summary>Calls a helper of app.js. The browser can close at any time when the window goes to the notification area; then there is nothing to do.</summary>
    protected async Task RunJsAsync(string name, params object?[] args)
    {
        try { await Js.InvokeVoidAsync(name, args); }
        catch (Exception e) when (e is JSException or JSDisconnectedException or OperationCanceledException or ObjectDisposedException) { AppLog.Warn("page", name + ": " + e.Message); }
    }

    public virtual void Dispose()
    {
        Disposed = true;
        Ui.Changed -= OnUiChanged;
        GC.SuppressFinalize(this);
    }
}
