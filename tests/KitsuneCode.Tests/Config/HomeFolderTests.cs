using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

/// <summary>KITSUNECODE_HOME as the config folder, and what the first-run setup writes there.</summary>
public class HomeFolderTests
{
    [Fact]
    public async Task KITSUNECODE_HOME_is_the_config_folder_and_empty_means_the_default()
    {
        using var dir = new TempDir();
        string profile = Directory.CreateDirectory(dir.Combine("profile")).FullName;
        string home = dir.Combine("bench-home");

        Assert.Equal(0, (await KcProcess.RunAsync(profile, home, "sessions", "--live")).Exit);
        Assert.True(File.Exists(Path.Combine(home, "sessions.db")));
        Assert.True(File.Exists(Path.Combine(home, "config.json")));
        Assert.True(Directory.Exists(Path.Combine(home, "agents")));
        Assert.False(Directory.Exists(Path.Combine(profile, ".config")));

        Assert.Equal(0, (await KcProcess.RunAsync(profile, string.Empty, "sessions", "--live")).Exit);
        Assert.True(File.Exists(Path.Combine(profile, ".config", "kitsunecode", "sessions.db")));
    }

    [Fact]
    public void The_default_agent_made_in_another_home_names_that_homes_skills_folder()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Combine("home"));
        KitsuneCode.Core.Setup.FirstRunSetup.Ensure(paths, () => new ShellConfig());
        Assert.Contains(paths.SkillsDir.Replace("\\", "/"), File.ReadAllText(Path.Combine(paths.AgentsDir, "build.json")).Replace("\\\\", "/"));
    }
}
