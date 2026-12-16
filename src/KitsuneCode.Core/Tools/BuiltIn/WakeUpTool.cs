using System.Text.Json;
using KitsuneCode.Core.Agent;

namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>
/// <c>wakeup</c>: the model schedules a turn of its own, <c>delay</c> seconds after the current turn ends, started by <c>prompt</c>. One-off; a second call replaces
/// the pending one. Offered only where scheduled turns fire (<see cref="AgentSession.CanSchedule"/>), and only to an agent that lists it.
/// </summary>
public sealed class WakeUpTool(AgentSession session) : ITool
{
    public const string ToolName = "wakeup";

    public string Name => ToolName;

    public string Description =>
        """
        Schedules a turn for yourself: delay seconds after this turn ends, you get prompt as a new message and carry on from there. Use it to come back to something that takes time (a build, a deploy, a job) instead of waiting in a tool call. It fires once; to keep checking, call it again in the turn it starts. You have one wake-up at a time: a new call replaces the one pending. A message from the user neither cancels nor delays it.
        """;

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "delay": { "type": "integer", "description": "Seconds after this turn ends, from 10 to 86400 (24 hours)" },
            "prompt": { "type": "string", "description": "The message you get when you wake up: what to check and what to do next, written to make sense on its own" },
            "description": { "type": "string", "description": "A few words saying what you are waiting for, such as 'the build to finish'; shown to the user" }
          },
          "required": ["delay", "prompt", "description"]
        }
        """);

    public Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        int delay = ToolArgs.OptionalInt(input, "delay") ?? throw new ToolArgumentException("The required parameter 'delay' is missing.");
        string prompt = Required(input, "prompt");
        string description = Required(input, "description");
        ScheduleEntry? replaced;
        try
        {
            replaced = session.ScheduleWakeUp(TimeSpan.FromSeconds(delay), prompt, description);
        }
        catch (SessionException e)
        {
            return Task.FromResult(new ToolResult(e.Message, IsError: true));
        }

        string text = $"Scheduled: you wake up {delay} s after this turn ends, waiting for {description}. A newer wakeup call replaces this one.";
        if (replaced is not null)
        {
            text += $" It replaced the wake-up that waited for {replaced.Label}.";
        }

        return Task.FromResult(new ToolResult(text));
    }

    private static string Required(JsonElement input, string name)
    {
        string value = ToolArgs.String(input, name).Trim();
        return value.Length > 0 ? value : throw new ToolArgumentException($"The parameter '{name}' must not be empty.");
    }
}
