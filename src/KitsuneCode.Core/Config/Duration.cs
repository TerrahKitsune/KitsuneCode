namespace KitsuneCode.Core.Config;

/// <summary>Durations such as <c>45m</c>, <c>90s</c>, <c>2h</c> or <c>1h30m</c>; zero, and amounts over 100000 per unit, are refused.</summary>
public static class Duration
{
    public static bool TryParse(string text, out TimeSpan value)
    {
        value = TimeSpan.Zero;
        text = text.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        int i = 0;
        while (i < text.Length)
        {
            int start = i;
            while (i < text.Length && char.IsDigit(text[i]))
            {
                i++;
            }

            if (i == start || i == text.Length)
            {
                return false;
            }

            if (!int.TryParse(text[start..i], out int amount) || amount > 100_000)
            {
                return false;
            }

            TimeSpan? part = text[i++] switch
            {
                'h' => TimeSpan.FromHours(amount),
                'm' => TimeSpan.FromMinutes(amount),
                's' => TimeSpan.FromSeconds(amount),
                _ => null,
            };
            if (part is null)
            {
                return false;
            }

            value += part.Value;
        }
        return value > TimeSpan.Zero;
    }

    public static string Format(TimeSpan value) =>
        value.TotalSeconds % 60 != 0 ? $"{(int)value.TotalSeconds}s" : value.TotalMinutes % 60 != 0 ? $"{(int)value.TotalMinutes}m" : $"{(int)value.TotalHours}h";
}
