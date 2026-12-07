using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Skills;

namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>
/// <c>review_read</c>: the messages of the session under review, as text, so a reviewer can see what the work was and what was done to
/// it. Only the session's own messages, not those of its sub-agents. Offered to a reviewer only, whatever its agent's <c>tools</c> say.
/// </summary>
public sealed class ReviewReadTool(AgentSession reviewer) : IImplicitTool
{
    public const string ToolName = "review_read";

    public string Name => ToolName;

    public string Description =>
        "Reads the conversation of the session under review: what was asked and what the agent said and did, one line per tool call. " +
        "Use search to keep only the messages that mention a text, and last to keep only the newest ones, so a long conversation is not read whole.";

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "search": { "type": "string", "description": "Keep only the messages whose text, tool arguments or tool output contain this (case is ignored)" },
            "last": { "type": "integer", "minimum": 1, "description": "Keep only the newest this many messages (of those that match search)" }
          }
        }
        """);

    public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        string? search = ToolArgs.OptionalString(input, "search");
        int? last = ToolArgs.OptionalInt(input, "last");
        if (last is < 1)
        {
            throw new ToolArgumentException("The parameter 'last' must be at least 1.");
        }

        var messages = reviewer.ReviewedMessages().Where(m => m.SubagentId is null).ToList();
        if (!string.IsNullOrEmpty(search))
        {
            messages = [.. messages.Where(m => Mentions(m, search))];
        }

        if (last is { } count && messages.Count > count)
        {
            messages = [.. messages.Skip(messages.Count - count)];
        }

        return Task.FromResult(new ToolResult(messages.Count == 0 ? "No messages match." : TranscriptText.Render(messages)));
    }

    private static bool Mentions(Message message, string search)
    {
        foreach (var part in message.Parts)
        {
            bool found = part switch
            {
                TextPart text => text.Text.Contains(search, StringComparison.OrdinalIgnoreCase),
                ToolCallPart call => call.Input.ToString().Contains(search, StringComparison.OrdinalIgnoreCase)
                    || call.Output.Contains(search, StringComparison.OrdinalIgnoreCase),
                _ => false,
            };
            if (found)
            {
                return true;
            }
        }

        return false;
    }
}
