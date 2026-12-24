namespace AgentRepos.App;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
        Palette.Use(this);
        RequestedThemeChanged += (_, _) => Palette.Use(this);
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        bool ok = MauiProgram.StartupError is null;
        var bar = new TitleBar { Title = "AgentRepos", HeightRequest = 36 };
        bar.SetDynamicResource(TitleBar.BackgroundColorProperty, "Page");
        bar.SetDynamicResource(TitleBar.ForegroundColorProperty, "Ink2");
        if (ok)
        {
            var back = new IconButton { Icon = "back", Kind = ButtonKind.Quiet, AutomationId = "back", Margin = new(6, 0, 0, 0), VerticalOptions = LayoutOptions.Center, IsEnabled = false };
            ToolTipProperties.SetText(back, "Back (Alt + Left)");
            back.Clicked += (_, _) => MauiProgram.Ui!.Back();
            Nav.Changed += () => back.IsEnabled = Nav.CanGoBack;
            bar.LeadingContent = back;
        }
        return new(ok ? new MainPage() : new StartFailedPage()) { Title = "AgentRepos", TitleBar = bar };
    }
}
