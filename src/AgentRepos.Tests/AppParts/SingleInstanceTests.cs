using AgentRepos.AppParts;

namespace AgentRepos.Tests.AppParts;

public sealed class SingleInstanceTests : IDisposable
{
    static readonly StartCommand Open = new(StartAction.Show, "todo"), Exit = new(StartAction.Exit);
    static readonly TimeSpan Long = TimeSpan.FromMinutes(2), Short = TimeSpan.FromMilliseconds(1);
    readonly TestFolder _folder = new();
    string File => Path.Combine(_folder.Path, "app.lock");
    public void Dispose() => _folder.Dispose();

    [Fact]
    public void OneProcessHasTheFolder()
    {
        using (var first = InstanceLock.TryTake(File))
        {
            Assert.NotNull(first);
            Assert.Null(InstanceLock.TryTake(File));
            // The same folder with another text of the path.
            Assert.Null(InstanceLock.TryTake(Path.Combine(_folder.Path.ToUpperInvariant(), ".", "APP.LOCK")));
            Assert.Equal(Environment.ProcessId, InstanceLock.OwnerOf(File));
        }
        using var second = InstanceLock.TryTake(File); // the file of the last run is there
        Assert.NotNull(second);
    }

    [Fact]
    public void AnotherProblemIsNoSecondInstance() => Assert.ThrowsAny<IOException>(() => InstanceLock.TryTake(Path.Combine(_folder.Path, "gone", "app.lock")));

    [Fact]
    public void AStartWaitsForAnAppThatStarts()
    {
        int n = 0; // the window comes later
        Assert.Equal(StartResult.Done, SingleInstance.Enter(Open, () => false, c => c == Open && ++n == 3, Long));
        Assert.Equal(3, n);
    }

    [Fact]
    public void AStartWaitsForTheEndOfTheOldApp()
    {
        int n = 0;
        Assert.Equal(StartResult.Start, SingleInstance.Enter(Open, () => ++n == 3, _ => false, Long));
    }

    [Fact]
    public void ExitDoesNotStartTheApp() => Assert.Equal(StartResult.Done, SingleInstance.Enter(Exit, () => true, _ => throw new InvalidOperationException(), Long));

    [Fact]
    public void ExitWaitsForTheEnd()
    {
        int sent = 0, asked = 0;
        Assert.Equal(StartResult.Done, SingleInstance.Enter(Exit, () => ++asked == 4, _ => ++sent > 0, Long));
        Assert.Equal((1, 4), (sent, asked));
        Assert.Equal(StartResult.NoAnswer, SingleInstance.Enter(Exit, () => false, _ => true, Short));
    }

    [Fact]
    public void NoAnswerIsReported() => Assert.Equal(StartResult.NoAnswer, SingleInstance.Enter(Open, () => false, _ => false, Short));
}
