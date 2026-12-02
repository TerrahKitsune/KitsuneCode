using System.Text.Json;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

/// <summary>A tool that holds the run until the test lets it go, so a session can be observed mid-run.</summary>
internal sealed class GateTool : ITool
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Name => "gate";
    public string Description => "Waits for the test.";
    public JsonElement Parameters => JsonDocument.Parse("""{"type":"object"}""").RootElement;

    public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        Entered.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
        return new ToolResult("released");
    }
}
