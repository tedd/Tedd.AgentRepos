namespace AgentRepos.App;

public partial class App : Application
{
    public App() => InitializeComponent();

    protected override Window CreateWindow(IActivationState? activationState) =>
        new(new MainPage()) { Title = "AgentRepos", TitleBar = new TitleBar { Title = "AgentRepos", HeightRequest = 32 } };
}
