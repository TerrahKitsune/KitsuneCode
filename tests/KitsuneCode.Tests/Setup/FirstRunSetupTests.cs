using KitsuneCode.Core.Config;
using KitsuneCode.Core.Setup;

namespace KitsuneCode.Tests.Setup;

public class FirstRunSetupTests
{
    [Fact]
    public void Creates_every_file_and_loads_cleanly()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Combine(".config", "kitsunecode"));

        var created = FirstRunSetup.Ensure(paths, FakeBash);

        foreach (var path in new[] { paths.ConfigFile, paths.McpFile, Path.Combine(paths.AgentsDir, "build.json"), Path.Combine(paths.AgentsDir, "plan.json"), Path.Combine(paths.AgentsDir, "coordinator.json") })
        {
            Assert.True(File.Exists(path), path);
        }

        foreach (var path in new[] { paths.SkillsDir, paths.LogsDir })
        {
            Assert.True(Directory.Exists(path), path);
        }

        Assert.Contains(paths.ConfigFile, created);
        Assert.EndsWith("config.json", paths.ConfigFile);
        Assert.True(Directory.Exists(paths.ProvidersDir));
        Assert.Empty(ConfigLoader.Load(paths).App.Providers);

        var config = ConfigLoader.Load(paths);
        Assert.Equal(@"C:\Git\bin\bash.exe", config.App.Shell!.Path);
        Assert.Null(config.App.Defaults.Model); // providers and models are added by the window or provider files
        var build = config.Agent("build");
        Assert.Equal(["AGENTS.md"], build.ContextFiles);
        Assert.Equal(Permission.Allow, build.Tools["read"]);
        Assert.Equal(Permission.Ask, build.Tools["bash"]);
        var plan = config.Agent("plan");
        Assert.Equal(["read", "list", "glob", "grep", "webfetch", "websearch", "question", "subagent"], plan.Tools.Keys);
        Assert.Equal(Permission.Allow, build.Tools["subagent"]);
        Assert.DoesNotContain("subagent", config.Agent("coordinator").Tools.Keys);
        Assert.False(string.IsNullOrWhiteSpace(plan.SystemPrompt));

        var coordinator = config.Agent("coordinator");
        Assert.Equal(new[] { "glob", "grep", "list", "question", "read", "session_answer", "session_list", "session_read", "session_send", "session_start", "session_stop", "session_wait" }, coordinator.Tools.Keys.Order());
        Assert.DoesNotContain(coordinator.Tools.Keys, k => k is "edit" or "write" or "bash");
        Assert.All(coordinator.Tools.Values, p => Assert.Equal(Permission.Allow, p));
        Assert.Equal(Permission.Ask, coordinator.ChildPermissions["*"]);
        Assert.Equal(Permission.Ask, KitsuneCode.Core.Tools.PermissionRules.For(coordinator.ChildPermissions, "bash")!);
        Assert.Contains("session_wait", coordinator.SystemPrompt);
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

    private static ShellConfig FakeBash() => new() { Kind = ShellKind.Bash, Path = @"C:\Git\bin\bash.exe" };

    private static Dictionary<string, string> Snapshot(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .ToDictionary(p => p, p => File.Exists(p) ? File.ReadAllText(p) + File.GetLastWriteTimeUtc(p).Ticks : "dir");
}
