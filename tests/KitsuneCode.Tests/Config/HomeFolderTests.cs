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

    [Theory]
    [InlineData("~", "")]
    [InlineData("~/skills", "/skills")]
    [InlineData("~\\hooks\\check.cmd --fast", "\\hooks\\check.cmd --fast")]
    public void A_configured_path_that_starts_with_a_tilde_starts_at_the_home_folder(string written, string underHome)
    {
        Assert.Equal(KitsunePaths.UserProfile + underHome, KitsunePaths.Expand(written));
    }

    [Theory]
    [InlineData("C:/work/~/skills")]
    [InlineData("~skills")]
    [InlineData("tool --home ~/x")]
    public void A_tilde_anywhere_else_in_a_configured_path_is_left_as_written(string written)
    {
        Assert.Equal(written, KitsunePaths.Expand(written));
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
