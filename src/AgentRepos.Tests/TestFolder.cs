namespace AgentRepos.Tests;

/// <summary>A new folder for one test. AGENTREPOS_TEST_ROOT moves the parent folder, else the build output is used.</summary>
public sealed class TestFolder : IDisposable
{
    public string Path { get; }

    public TestFolder()
    {
        var root = Environment.GetEnvironmentVariable("AGENTREPOS_TEST_ROOT") is { Length: > 0 } r ? r : System.IO.Path.Combine(AppContext.BaseDirectory, "tmp");
        Path = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, Guid.NewGuid().ToString("N")[..12]));
        Directory.CreateDirectory(Path);
    }

    public string this[string relative] => System.IO.Path.Combine(Path, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

    public string Write(string relative, string text)
    {
        var p = this[relative];
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        return p;
    }

    public void Dispose()
    {
        for (int i = 0; i < 5; i++)
        {
            try
            {
                if (!Directory.Exists(Path)) return;
                // git makes its object files read-only
                foreach (var f in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(Path, true);
                return;
            }
            catch (IOException) { Thread.Sleep(50 << i); }
            catch (UnauthorizedAccessException) { Thread.Sleep(50 << i); }
        }
    }
}
