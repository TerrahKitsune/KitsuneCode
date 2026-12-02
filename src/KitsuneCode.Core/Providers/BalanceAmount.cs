namespace KitsuneCode.Core.Providers;

/// <summary>One currency's total, as the API wrote it (a string, so nothing is rounded).</summary>
public sealed record BalanceAmount(string Currency, string Total)
{
    public string Shown => Currency switch { "USD" => "$" + Total, "CNY" => "¥" + Total, _ => $"{Total} {Currency}" };
}
