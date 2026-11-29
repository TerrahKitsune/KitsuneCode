namespace KitsuneCode.Core.Config;

/// <summary>The colours offered for a new agent: ones that read well on a dark terminal, the default agents' among them.</summary>
public static class AgentColors
{
    public static IReadOnlyList<string> Palette { get; } =
    [
        "#5fafff", "#c792ea", "#ffaf5f", "#5fd7af", "#87d75f", "#ff8787",
        "#ffd75f", "#5fd7ff", "#ff87d7", "#d7af87", "#af87ff", "#87afaf",
    ];

    /// <summary>A palette colour no agent uses yet, or any palette colour when every one is used.</summary>
    public static string Pick(IEnumerable<string?> used, Random random)
    {
        var taken = used.OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var free = Palette.Where(c => !taken.Contains(c)).ToList();
        var from = free.Count > 0 ? free : Palette;
        return from[random.Next(from.Count)];
    }
}
