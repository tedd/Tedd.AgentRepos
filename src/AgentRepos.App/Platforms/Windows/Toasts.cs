using AgentRepos.Core;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace AgentRepos.App.WinUI;

/// <summary>Windows pop-ups. Windows can hide them (Do not disturb, full screen), so the app shows the same text in its own window too.</summary>
static class Toasts
{
    static bool _ready;
    /// <summary>Null when Windows shows pop-ups; else the reason, for Settings.</summary>
    public static string? Problem { get; private set; }

    public static void Start()
    {
        // For automated runs: no registration in Windows.
        if (Environment.GetEnvironmentVariable("AGENTREPOS_NO_TOAST") is "1") { Problem = "Switched off by AGENTREPOS_NO_TOAST."; return; }
        try
        {
            if (!AppNotificationManager.IsSupported()) { Problem = "This Windows session does not support pop-ups."; return; }
            var m = AppNotificationManager.Default;
            // The handler must exist before Register, else a click starts a second process.
            m.NotificationInvoked += (_, e) => Desktop.OnUi(() => Desktop.Show(RouteOf(e)));
            m.Register("AgentRepos", new Uri(Path.Combine(AppContext.BaseDirectory, "appicon.ico")));
            _ready = true;
            UpdateState();
        }
        catch (Exception ex) { Problem = "Windows refused the registration: " + ex.Message; AppLog.Error("toast", ex); }
    }

    /// <summary>The user can switch pop-ups on and off in Windows at any time.</summary>
    /// <returns>True when <see cref="Problem"/> changed.</returns>
    public static bool UpdateState()
    {
        if (!_ready) return false;
        var before = Problem;
        try { Problem = ProblemOf(AppNotificationManager.Default.Setting); }
        catch (Exception ex) { AppLog.Warn("toast", ex.Message); }
        return Problem != before;
    }

    static string? ProblemOf(AppNotificationSetting s) => s switch
    {
        AppNotificationSetting.Enabled => null,
        AppNotificationSetting.DisabledForUser => "Pop-ups are off in the Windows settings.",
        AppNotificationSetting.DisabledForApplication => "Pop-ups of AgentRepos are off in the Windows settings.",
        AppNotificationSetting.DisabledByGroupPolicy => "A group policy switches pop-ups off.",
        _ => "Windows does not show pop-ups of this app."
    };

    /// <param name="group">A new pop-up with the same group replaces the old one, for example one per repository.</param>
    public static void Show(string title, string text, string? attribution, string route, string group)
    {
        if (!_ready) return;
        try
        {
            var b = new AppNotificationBuilder().AddArgument("route", route).AddText(title).AddText(text).SetGroup("repo").SetTag(Tag(group));
            if (attribution is not null) b.SetAttributionText(attribution);
            var n = b.BuildNotification();
            n.Expiration = DateTimeOffset.Now.AddDays(1);
            AppNotificationManager.Default.Show(n);
        }
        catch (Exception ex) { AppLog.Error("toast", ex); }
    }

    static string Tag(string s) => s.Length <= 60 ? s : s[..60];

    static string? RouteOf(AppNotificationActivatedEventArgs e) => e.Arguments.TryGetValue("route", out var r) ? r : null;

    /// <summary>The page of the pop-up that started this process. Null for all other starts.</summary>
    public static string? RouteOfStart()
    {
        try
        {
            // Not on the calling thread: it can be a single-threaded apartment without a message loop.
            var t = Task.Run(() => AppInstance.GetCurrent().GetActivatedEventArgs() is { Kind: ExtendedActivationKind.AppNotification, Data: AppNotificationActivatedEventArgs e } ? RouteOf(e) : null);
            return t.Wait(TimeSpan.FromSeconds(5)) ? t.Result : null;
        }
        catch (AggregateException e) { AppLog.Error("toast", e); return null; }
    }

    public static void Stop()
    {
        if (!_ready) return;
        try { AppNotificationManager.Default.Unregister(); } catch (Exception ex) { AppLog.Warn("toast", ex.Message); }
    }
}
