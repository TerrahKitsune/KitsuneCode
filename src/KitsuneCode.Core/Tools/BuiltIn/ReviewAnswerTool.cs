using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Skills;

namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>
/// <c>review_answer</c>: the reviewer's answer, which ends its run. Offered to a reviewer only, whatever its agent's <c>tools</c> say.
/// </summary>
public sealed class ReviewAnswerTool(AgentSession reviewer) : IImplicitTool
{
    public const string ToolName = "review_answer";

    public string Name => ToolName;

    public string Description =>
        "Gives your answer to the review and ends it: whether the work meets the text you were asked to check. Call it once, when you have judged. " +
        "complete: the text holds for the work. incomplete: it does not, or you could not show that it does. impossible: the agent and tools at hand " +
        "have no way to do or to check what the text asks for. The reason says what you checked and what you found, so the person can act on it.";

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "verdict": { "type": "string", "enum": ["complete", "incomplete", "impossible"], "description": "Your judgement" },
            "reason": { "type": "string", "description": "What you checked and what you found" }
          },
          "required": ["verdict", "reason"]
        }
        """);

    public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string name = ToolArgs.String(input, "verdict");
        if (!ReviewResult.TryParseAnswer(name, out var verdict))
        {
            throw new ToolArgumentException($"The verdict '{name}' is not one of complete, incomplete, impossible.");
        }

        string reason = ToolArgs.String(input, "reason").Trim();
        if (reason.Length == 0)
        {
            throw new ToolArgumentException("The reason must not be empty.");
        }

        if (!reviewer.RecordReviewAnswer(verdict, reason))
        {
            return Task.FromResult(ToolResult.Error("The review has been answered already."));
        }

        return Task.FromResult(new ToolResult("Answer recorded. The review ends."));
    }
}
