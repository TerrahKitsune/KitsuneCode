// Tool name and description follow opencode's question tool (MIT, https://github.com/anomalyco/opencode); the shape
// of the arguments is Claude Code's AskUserQuestion.
namespace KitsuneCode.Core.Tools.BuiltIn;

public sealed record QuestionOption(string Label, string Description);
