using KitsuneCode.Core.Providers;

namespace KitsuneCode.Core.Agent;

/// <summary>What a review came to.</summary>
/// <param name="Verdict">The reviewer's answer, or <see cref="ReviewVerdict.NoAnswer"/>.</param>
/// <param name="Reason">The reviewer's reason; for <see cref="ReviewVerdict.NoAnswer"/>, why there is no answer (it stopped, hit a limit, failed or was cancelled).</param>
/// <param name="LastText">For <see cref="ReviewVerdict.NoAnswer"/>, the last thing the reviewer wrote, if it wrote anything.</param>
/// <param name="ErrorKind">For <see cref="ReviewVerdict.NoAnswer"/>, what failed when the reviewer ended on a provider error; null otherwise.</param>
public sealed record ReviewResult(ReviewVerdict Verdict, string Reason, string? LastText = null, ProviderErrorKind? ErrorKind = null)
{
    /// <summary>The verdict as the reviewer's tool and the command's answer name it.</summary>
    public string VerdictName => NameOf(Verdict);

    public static string NameOf(ReviewVerdict verdict) => verdict switch
    {
        ReviewVerdict.Complete => "complete",
        ReviewVerdict.Incomplete => "incomplete",
        ReviewVerdict.Impossible => "impossible",
        _ => "no answer",
    };

    /// <summary>Reads a verdict the reviewer may answer with; <see cref="ReviewVerdict.NoAnswer"/> is not one of them.</summary>
    public static bool TryParseAnswer(string? name, out ReviewVerdict verdict)
    {
        verdict = name?.Trim().ToLowerInvariant() switch
        {
            "complete" => ReviewVerdict.Complete,
            "incomplete" => ReviewVerdict.Incomplete,
            "impossible" => ReviewVerdict.Impossible,
            _ => ReviewVerdict.NoAnswer,
        };
        return verdict != ReviewVerdict.NoAnswer;
    }
}
