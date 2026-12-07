namespace KitsuneCode.Core.Agent;

/// <summary>
/// The user message (<see cref="Source"/>) that puts a review's answer into the session's conversation, and the reading of it back for a front
/// end that draws it: <c>Review of "&lt;text&gt;": &lt;verdict&gt;: &lt;reason&gt;</c>.
/// </summary>
public static class ReviewMessage
{
    public const string Source = "review";

    private const string Prefix = "Review of \"";

    private static readonly ReviewVerdict[] Verdicts = [ReviewVerdict.Complete, ReviewVerdict.Incomplete, ReviewVerdict.Impossible, ReviewVerdict.NoAnswer];

    /// <summary>The message for <paramref name="result"/>; for no answer it says the model failed to answer, why and what it last wrote.</summary>
    public static string Text(string reviewText, ReviewResult result)
    {
        string head = $"{Prefix}{reviewText}\": {result.VerdictName}: ";
        if (result.Verdict != ReviewVerdict.NoAnswer)
        {
            return head + result.Reason;
        }

        string failed = $"{head}the model failed to answer: {result.Reason}.";
        return result.LastText is { Length: > 0 } last ? $"{failed}\nIts last text:\n{last.Trim()}" : failed;
    }

    /// <summary>
    /// Reads a message made by <see cref="Text"/>: the text the work was checked against, the verdict and what follows it. False for any other text.
    /// The verdict is the first <c>": &lt;verdict&gt;: </c> after the prefix.
    /// </summary>
    public static bool TryRead(string message, out string reviewText, out ReviewVerdict verdict, out string reason)
    {
        reviewText = string.Empty;
        verdict = ReviewVerdict.NoAnswer;
        reason = string.Empty;
        if (!message.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        int bestAt = -1;
        string bestMarker = string.Empty;
        foreach (var candidate in Verdicts)
        {
            string marker = $"\": {ReviewResult.NameOf(candidate)}: ";
            int at = message.IndexOf(marker, Prefix.Length, StringComparison.Ordinal);
            if (at >= 0 && (bestAt < 0 || at < bestAt))
            {
                bestAt = at;
                bestMarker = marker;
                verdict = candidate;
            }
        }

        if (bestAt < 0)
        {
            return false;
        }

        reviewText = message[Prefix.Length..bestAt];
        reason = message[(bestAt + bestMarker.Length)..];
        return true;
    }
}
