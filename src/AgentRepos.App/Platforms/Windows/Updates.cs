using System.Diagnostics;
using AgentRepos.Core;
using AgentRepos.Core.Storage;
using AgentRepos.Core.Updates;

namespace AgentRepos.App.WinUI;

/// <summary>The updates of this copy of the app: when it looks for them, and the start of the setup program.</summary>
static class Updates
{
    /// <summary>The setup program puts this file beside the app. A copy without it, such as a build of a developer, cannot replace itself.</summary>
    static readonly bool Installed = File.Exists(Path.Combine(AppContext.BaseDirectory, "installed.txt"));
    /// <summary>For tests: another address that answers like GitHub.</summary>
    static readonly Uri? Feed = Uri.TryCreate(Environment.GetEnvironmentVariable("AGENTREPOS_UPDATE_FEED"), UriKind.Absolute, out var u) ? u : null;

    /// <summary>Null when this copy does not update itself.</summary>
    public static Updater? Updater { get; private set; }
    static bool _started;

    public static void Start(SettingsStore settings)
    {
        if (!Installed || (MauiProgram.IsDemo && Feed is null)) return;
        var version = typeof(Updates).Assembly.GetName().Version!;
        Updater = new(settings, Path.Combine(AppFolders.Data, "updates"), new(version.Major, version.Minor, version.Build), Feed);
        Updater.Found += r =>
        {
            // The window asks. While the user does not work in it, a pop-up tells about the question.
            if (!Desktop.IsActive && settings.Current.Notifications.Enabled) Toasts.Show($"AgentRepos {r.Version} is available", "Open AgentRepos to update or to skip this version.", null, "", "update");
        };
        Updater.InstallNow += () => Desktop.OnUi(() => { if (StartSetup(openAfter: true)) Desktop.Exit(); });
        Updater.Start();
    }

    /// <summary>For the end of the app. Does nothing when the user did not choose an update or when it is not loaded yet. Then the next start asks again.</summary>
    public static void AtExit() { if (!_started) StartSetup(openAfter: false); Updater?.Dispose(); }

    static bool StartSetup(bool openAfter)
    {
        if (Updater is not { State.Release: { } r } updater) return false;
        if (updater.TakeSetup() is not { } setup)
        {
            if (openAfter) updater.Fail(r, "The setup program is not usable any more.");
            return false;
        }
        try
        {
            // The setup program waits for the end of this process, because Windows does not replace files in use.
            var p = new ProcessStartInfo(setup)
            {
                UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(setup)!,
                ArgumentList = { openAfter ? "/SILENT" : "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/SP-", "/WAITFOR=" + Environment.ProcessId, "/OPENAFTER=" + (openAfter ? 1 : 0),
                    "/DIR=" + Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), "/LOG=" + Path.Combine(AppFolders.Data, "logs", "update.log") }
            };
            Process.Start(p)?.Dispose();
            AppLog.Info("update", $"The setup program of version {r.Version} started.");
            return _started = true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            AppLog.Error("update", e);
            if (openAfter) updater.Fail(r, "Windows did not start the setup program: " + e.Message);
            return false;
        }
    }
}
