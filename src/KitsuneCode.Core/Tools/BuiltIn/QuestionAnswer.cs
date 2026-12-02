// Tool name and description follow opencode's question tool (MIT, https://github.com/anomalyco/opencode); the shape
// of the arguments is Claude Code's AskUserQuestion.
namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>What the user picked for one question, and the text they typed under "Other" if any.</summary>
public sealed record QuestionAnswer(IReadOnlyList<string> Chosen, string? Other);
