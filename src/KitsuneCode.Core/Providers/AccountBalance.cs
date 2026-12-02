namespace KitsuneCode.Core.Providers;

/// <summary>A vendor account's balance as its API reports it: whether it is enough to make calls, and the total per currency.</summary>
public sealed record AccountBalance(bool Available, IReadOnlyList<BalanceAmount> Amounts)
{
    /// <summary>For the status bar and <c>kc providers</c>: <c>balance $8.42</c>, <c>balance $8.42, ¥110.00</c>.</summary>
    public string Text => "balance " + (Amounts.Count == 0 ? "?" : string.Join(", ", Amounts.Select(a => a.Shown)));
}
