using AgentRepos.Core.Agents;
using AgentRepos.Core.Agents.Antigravity;
using AgentRepos.Core.Agents.Claude;
using AgentRepos.Core.Agents.Codex;
using AgentRepos.Core.Agents.Cursor;
using AgentRepos.Core.Demo;
using AgentRepos.Core.Monitoring;
using Microsoft.Maui.LifecycleEvents;

namespace AgentRepos.App;

public static class MauiProgram
{
    public static bool IsDemo { get; } = Environment.GetEnvironmentVariable("AGENTREPOS_DEMO") is "1";
    public static SettingsStore? Settings { get; private set; }
    public static TrackerEngine? Engine { get; private set; }
    public static UiState? Ui { get; private set; }
    /// <summary>The engine did not start, for example because the index file is damaged. Then only this text is shown.</summary>
    public static Exception? StartupError { get; private set; }

    public static MauiApp CreateMauiApp()
    {
        try { Engine = CreateEngine(); Settings = Engine.Settings; }
        catch (Exception e) { StartupError = e; AppLog.Error("start", e); }

        var builder = MauiApp.CreateBuilder();
        RowsView.Setup();
        TextSetup.Setup();
        builder.UseMauiApp<App>().ConfigureLifecycleEvents(l => l.AddWindows(w => w.OnWindowCreated(Desktop.OnWindowCreated)))
            .ConfigureMauiHandlers(h => h.AddHandler<Icon, IconHandler>().AddHandler<AgentIcon, AgentIconHandler>().AddHandler<Badge, BadgeHandler>()
                .AddHandler<IconButton, IconButtonHandler>().AddHandler<Tabs, TabsHandler>().AddHandler<Meter, MeterHandler>().AddHandler<TreeLines, TreeLinesHandler>()
                .AddHandler<Check, CheckHandler>().AddHandler<BranchBox, BranchBoxHandler>().AddHandler<MessageText, MessageTextHandler>());
        if (Engine is { } engine)
        {
            Ui = new UiState(engine);
            engine.Start();
            Updates.Start(engine.Settings);
        }
        AppLog.Info("start", "Version " + typeof(MauiProgram).Assembly.GetName().Version?.ToString(3) + ", data in " + AppFolders.Data);
        return builder.Build();
    }

    static TrackerEngine CreateEngine()
    {
        if (IsDemo) return CreateDemo();
        var settings = new SettingsStore(Path.Combine(AppFolders.Data, "settings.json"));
        var index = new IndexStore(Path.Combine(AppFolders.Data, "index.db"));
        var paths = AgentPaths.Current;
        return new(settings, index, new RepoReader(Path.Combine(AppFolders.Data, "git-objects")), new ChangeMonitor(index), new Attributor(),
            [new ClaudeSource(paths), new CodexSource(paths), new AntigravitySource(paths), new CursorSource(paths)]);
    }

    /// <summary>Invented data in its own folder. The dates are relative to now, so the folder is made new at every start.</summary>
    static TrackerEngine CreateDemo()
    {
        var folder = Path.Combine(AppFolders.Data, "demo");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        var settings = new SettingsStore(Path.Combine(folder, "settings.json"));
        settings.Update(_ => DemoData.Settings with { Theme = Environment.GetEnvironmentVariable("AGENTREPOS_THEME") ?? "auto" });
        var git = new DemoRepoReader();
        return new(settings, new IndexStore(Path.Combine(folder, "index.db")), git, new DemoMonitor(git), new Attributor(), DemoData.Sources);
    }

    static Task? _stop;

    public static void Stop() => Stop(TimeSpan.FromSeconds(8));

    /// <summary>For the end of the Windows session: Windows ends a program that needs more than some seconds. The engine saves its state first.</summary>
    public static void SaveNow() => Stop(TimeSpan.FromSeconds(4));

    static void Stop(TimeSpan limit)
    {
        if (Engine is null) return;
        try { (_stop ??= Task.Run(async () => await Engine.DisposeAsync())).Wait(limit); }
        catch (Exception e) { AppLog.Error("stop", e); }
    }
}
