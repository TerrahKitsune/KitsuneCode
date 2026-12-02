using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

/// <summary>The colours offered for a new agent, and the one it gets when the user picks Random.</summary>
public class AgentColorTests
{
    [Fact]
    public void The_palette_is_hex_and_has_the_default_agents_colours()
    {
        Assert.All(AgentColor.Palette, c => Assert.True(AgentColor.TryParse(c, out _), c));
        Assert.Subset(AgentColor.Palette.ToHashSet(), new HashSet<string> { "#5fafff", "#c792ea", "#ffaf5f" });
    }

    [Fact]
    public void Random_avoids_the_colours_other_agents_use()
    {
        var used = AgentColor.Palette.Skip(1).Select(c => c.ToUpperInvariant()).Append(null).ToList();
        for (int seed = 0; seed < 20; seed++)
        {
            Assert.Equal(AgentColor.Palette[0], AgentColor.Pick(used, new Random(seed)));
        }
    }

    [Fact]
    public void Random_takes_any_palette_colour_when_all_are_used()
    {
        var picks = Enumerable.Range(0, 50).Select(seed => AgentColor.Pick(AgentColor.Palette, new Random(seed))).ToHashSet();
        Assert.Subset(AgentColor.Palette.ToHashSet(), picks);
        Assert.True(picks.Count > 1);
    }
}
