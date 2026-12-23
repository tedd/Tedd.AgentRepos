using AgentRepos.Core.Monitoring;

namespace AgentRepos.Core.Git;

/// <summary>
/// Names of files and folders that a program can make again. Only for files that .gitignore hides: everything else there can be work, for example
/// .env, data or notes. "out" and "artifacts" are not in the list, because agents also write their results there.
/// </summary>
internal static class BuildOutput
{
    static readonly HashSet<string> Names = new([.. NoiseFolders.Default,
        "dist", "target", "build", "packages", "vendor", "coverage", "Debug", "Release", "x64", "x86", "ARM64", "AppPackages", "_ReSharper.Caches", ".ionide", ".sonarqube", "Generated Files",
        "bower_components", ".yarn", ".pnpm-store", ".parcel-cache", ".svelte-kit", ".angular", ".output", ".expo", ".nyc_output", ".sass-cache", ".vite", ".eslintcache", "storybook-static", "playwright-report", "test-results", ".vscode-test",
        ".tox", ".nox", ".eggs", ".ruff_cache", ".hypothesis", ".ipynb_checkpoints", "htmlcov", ".coverage", ".dart_tool", "Pods", "DerivedData", ".terraform", "CMakeFiles", ".DS_Store", "Thumbs.db", "desktop.ini"], StringComparer.OrdinalIgnoreCase);
    static readonly string[] Endings = [".user", ".suo", ".log", ".tmp", ".cache", ".binlog", ".tsbuildinfo", ".pyc", ".pyo", ".egg-info", ".dll", ".exe", ".pdb", ".obj", ".o", ".class", ".swp"];

    public static bool Is(string name) => Names.Contains(name) || Endings.Any(e => name.Length > e.Length && name.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <param name="path">Relative, with '/', and with '/' at the end of a folder.</param>
    public static bool Contains(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(Is)
        // Claude Code writes the permissions of the user there, in each worktree
        || path.EndsWith(".claude/settings.local.json", StringComparison.OrdinalIgnoreCase);
}
