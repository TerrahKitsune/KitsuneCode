using System.Globalization;

namespace KitsuneCode.Core;

/// <summary>The timestamp formats of the stored data, JSON output and listings.</summary>
public static class Timestamps
{
    /// <summary>UTC with milliseconds and a Z, as stored and in JSON.</summary>
    public static string Utc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseUtc(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    /// <summary>Local time with its offset, for text output.</summary>
    public static string Local(DateTimeOffset t) => t.ToLocalTime().ToString("yyyy-MM-dd HH:mm (zzz)", CultureInfo.InvariantCulture);

    /// <summary>Local time to the minute, for lists.</summary>
    public static string LocalShort(DateTimeOffset t) => t.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
