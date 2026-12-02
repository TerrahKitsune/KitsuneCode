using System.Text.Json.Serialization;

namespace KitsuneCode.Core.Config;

/// <summary>
/// The reasoning levels a model allows: a list of names for OpenAI-compatible models
/// (sent as <c>reasoning_effort</c>), or level → thinking budget for Anthropic.
/// </summary>
[JsonConverter(typeof(ReasoningLevelsJsonConverter))]
public sealed class ReasoningLevels
{
    public ReasoningLevels(IReadOnlyList<string> names) => Names = names;

    public ReasoningLevels(IReadOnlyDictionary<string, int> budgets)
    {
        Budgets = budgets;
        Names = [.. budgets.Keys];
    }

    public IReadOnlyList<string> Names { get; }
    public IReadOnlyDictionary<string, int>? Budgets { get; }
}
