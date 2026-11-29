using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

/// <summary>The colour a new agent gets when the user picks Random.</summary>
public class AgentColorsTests
{
    [Fact]
    public void The_palette_is_hex_and_has_the_default_agents_colours()
    {
        Assert.All(AgentColors.Palette, c => Assert.True(AgentColor.TryParse(c, out _), c));
        Assert.Subset(AgentColors.Palette.ToHashSet(), new HashSet<string> { "#5fafff", "#c792ea", "#ffaf5f" });
    }

    [Fact]
    public void Random_avoids_the_colours_other_agents_use()
    {
        var used = AgentColors.Palette.Skip(1).Select(c => c.ToUpperInvariant()).Append(null).ToList();
        for (int seed = 0; seed < 20; seed++)
            Assert.Equal(AgentColors.Palette[0], AgentColors.Pick(used, new Random(seed)));
    }

    [Fact]
    public void Random_takes_any_palette_colour_when_all_are_used()
    {
        var picks = Enumerable.Range(0, 50).Select(seed => AgentColors.Pick(AgentColors.Palette, new Random(seed))).ToHashSet();
        Assert.Subset(AgentColors.Palette.ToHashSet(), picks);
        Assert.True(picks.Count > 1);
    }
}
