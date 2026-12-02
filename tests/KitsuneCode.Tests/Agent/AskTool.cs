using System.Text.Json;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Agent;

/// <summary>A tool that asks the user something (through the session's pending-input wrappers) and reports the answer as its output.</summary>
internal sealed class AskTool(Func<CancellationToken, Task<string>> ask) : ITool
{
    public string Name => "ask";
    public string Description => "Asks the user.";
    public JsonElement Parameters => JsonDocument.Parse("""{"type":"object"}""").RootElement;

    public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken) =>
        new(await ask(cancellationToken));
}
