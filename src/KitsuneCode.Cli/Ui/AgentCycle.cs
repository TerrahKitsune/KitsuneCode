namespace KitsuneCode.Cli.Ui;

/// <summary>Tab and Shift+Tab: the next or previous agent, in the order the agent picker lists them, wrapping round.</summary>
internal static class AgentCycle
{
    public static string Next(IReadOnlyList<string> names, string current, int direction)
    {
        if (names.Count == 0)
        {
            return current;
        }

        int at = names.ToList().FindIndex(n => n == current);
        if (at < 0)
        {
            return names[0];
        }

        return names[(((at + direction) % names.Count) + names.Count) % names.Count];
    }
}
