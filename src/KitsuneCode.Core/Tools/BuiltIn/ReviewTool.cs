using System.Text;
using System.Text.Json;
using KitsuneCode.Core.Agent;

namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>
/// <c>review</c>: has a reviewer check the agent's own work against a text and returns its verdict and reason. The reviewer is the one of
/// <c>/review</c> (<see cref="AgentSession.RunReviewAsync"/>). Offered to a session only: never to a sub-agent, a reviewer or a child session.
/// </summary>
public sealed class ReviewTool(AgentSession session) : ITool
{
    public const string ToolName = "review";

    public string Name => ToolName;

    public string Description =>
        $"""
        Has a reviewer check whether a text holds for the work done in this session, and returns its verdict and reason. Use it before you call your work done. The reviewer is a fresh agent with your agent's tools (without write and edit) on your own model ({session.Model.Name}); it reads this conversation and looks at the real state of the work. It changes nothing and can't ask anyone. Its steps and tool calls count toward this run's limits.

        Pass the user's own request (or the part of it you are checking), not your summary of what you did: a reviewer given your summary only checks your claims. The verdict is complete (the text holds), incomplete (it does not, or could not be shown) or impossible (the agent and tools at hand cannot do or check it); the reason says what was found.
        """;

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "text": { "type": "string", "description": "What the reviewer checks: the user's own request, in their words" },
            "description": { "type": "string", "description": "A few words saying what this call checks, for its title. The reviewer does not see it" }
          },
          "required": ["text"]
        }
        """);

    public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string text = ToolArgs.String(input, "text");
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ToolArgumentException("The parameter 'text' must say what to review.");
        }

        var review = await session.RunReviewAsync(context.CallId, text, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (review.Verdict != ReviewVerdict.NoAnswer)
        {
            return new ToolResult($"{review.VerdictName}: {review.Reason}");
        }

        var message = new StringBuilder($"The review ended without a verdict: {review.Reason}.");
        if (!string.IsNullOrWhiteSpace(review.LastText))
        {
            message.Append($"\nThe reviewer's last text:\n{review.LastText.Trim()}");
        }

        return new ToolResult(message.ToString(), IsError: true);
    }
}
