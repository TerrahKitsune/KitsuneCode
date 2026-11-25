using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Setup;

namespace KitsuneCode.Tests.Ui;

public class AgentCycleTests
{
    [Theory]
    [InlineData("a", 1, "b")]
    [InlineData("c", 1, "a")]
    [InlineData("a", -1, "c")]
    [InlineData("b", -1, "a")]
    [InlineData("gone", 1, "a")]
    public void Next_and_previous_wrap_round_and_an_unknown_current_starts_at_the_first(string current, int direction, string expected) =>
        Assert.Equal(expected, AgentCycle.Next(["a", "b", "c"], current, direction));

    [Fact]
    public void One_agent_cycles_to_itself_and_none_changes_nothing()
    {
        Assert.Equal("a", AgentCycle.Next(["a"], "a", 1));
        Assert.Equal("x", AgentCycle.Next([], "x", 1));
    }

    [Theory]
    [InlineData("#5fafff", 95, 175, 255)]
    [InlineData("#FFAF5F", 255, 175, 95)]
    [InlineData("#000000", 0, 0, 0)]
    public void A_hex_colour_parses(string text, int r, int g, int b)
    {
        Assert.True(AgentColor.TryParse(text, out var rgb));
        Assert.Equal(((byte)r, (byte)g, (byte)b), rgb);
    }

    [Theory]
    [InlineData("")]
    [InlineData("blue")]
    [InlineData("5fafff")]
    [InlineData("#5faff")]
    [InlineData("#5fafff0")]
    [InlineData("#gggggg")]
    [InlineData(null)]
    public void Anything_but_hex_is_not_a_colour(string? text) => Assert.False(AgentColor.TryParse(text, out _));

    [Fact]
    public void A_bad_colour_in_an_agent_file_is_a_config_error_naming_the_agent()
    {
        using var dir = new TempDir();
        dir.File("agents/pretty.json", """{ "name": "pretty", "color": "sky blue" }""");

        var e = Assert.Throws<ConfigException>(() => ConfigLoader.Load(new KitsunePaths(dir.Path)));

        Assert.Contains("color", e.Message);
        Assert.Contains("'pretty'", e.Message);
        Assert.Contains("#5fafff", e.Message);
    }

    [Fact]
    public void The_default_agents_have_their_colours_and_load()
    {
        using var dir = new TempDir();
        var paths = new KitsunePaths(dir.Path);
        FirstRunSetup.Ensure(paths, () => new ShellConfig { Kind = ShellKind.Bash, Path = "bash" });

        var config = ConfigLoader.Load(paths);

        Assert.Equal("#5fafff", config.Agent("build").Color);
        Assert.Equal("#ffaf5f", config.Agent("plan").Color);
        Assert.Equal("#c792ea", config.Agent("coordinator").Color);
    }
}
