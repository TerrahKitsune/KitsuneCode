using KitsuneCode.Core.Config;
using KitsuneCode.Core.Setup;

namespace KitsuneCode.Tests.Setup;

public class FirstRunSetupTests
{
    static ShellConfig FakeBash() => new() { Kind = ShellKind.Bash, Path = @"C:\Git\bin\bash.exe" };

    [Fact]
    public void Creates_every_file_and_loads_cleanly()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Combine(".config", "kitsunecode"));

        var created = FirstRunSetup.Ensure(paths, FakeBash);

        foreach (var path in new[] { paths.ConfigFile, paths.McpFile, Path.Combine(paths.AgentsDir, "build.json"), Path.Combine(paths.AgentsDir, "plan.json") })
            Assert.True(File.Exists(path), path);
        foreach (var path in new[] { paths.SkillsDir, paths.LogsDir })
            Assert.True(Directory.Exists(path), path);
        Assert.Contains(paths.ConfigFile, created);

        var config = ConfigLoader.Load(paths);
        Assert.Equal(@"C:\Git\bin\bash.exe", config.App.Shell!.Path);
        Assert.Equal("local", config.App.Defaults.Model);
        var build = config.Agent("build");
        Assert.Equal(["AGENTS.md"], build.ContextFiles);
        Assert.Equal(Permission.Allow, build.Tools["read"].Default);
        Assert.Equal(Permission.Ask, build.Tools["bash"].Default);
        var plan = config.Agent("plan");
        Assert.Equal(["read", "list", "glob", "grep", "webfetch", "websearch", "question"], plan.Tools.Keys);
        Assert.False(string.IsNullOrWhiteSpace(plan.SystemPrompt));
    }

    [Fact]
    public void A_second_run_changes_nothing()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Path);
        FirstRunSetup.Ensure(paths, FakeBash);
        File.WriteAllText(paths.McpFile, """{ "servers": { } } """);
        var before = Snapshot(paths.Root);

        var created = FirstRunSetup.Ensure(paths, () => throw new InvalidOperationException("must not detect again"));

        Assert.Empty(created);
        Assert.Equal(before, Snapshot(paths.Root));
    }

    static Dictionary<string, string> Snapshot(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .ToDictionary(p => p, p => File.Exists(p) ? File.ReadAllText(p) + File.GetLastWriteTimeUtc(p).Ticks : "dir");
}
