namespace KitsuneCode.Core.Agent;

/// <summary>A run limit was reached; the run ends with finish <c>limit</c>. A tool gate raises it too (the repeat guard, in a run nobody can answer).</summary>
public sealed class LimitReachedException(string limit) : Exception($"Run limit {limit} reached.")
{
    public string Limit { get; } = limit;
}
