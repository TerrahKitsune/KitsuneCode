using System.Text.Json;
using KitsuneCode.Core.Providers;

namespace KitsuneCode.Core.Tools;

/// <summary>The tools one agent offers the model, and how a call to one is run.</summary>
public class ToolBox(IEnumerable<ITool> tools)
{
    readonly Dictionary<string, ITool> _tools = tools.ToDictionary(t => t.Name);

    public IReadOnlyList<ToolDefinition> Definitions =>
        [.. _tools.Values.Select(t => new ToolDefinition(t.Name, t.Description, t.Parameters))];

    public virtual async Task<ToolResult> RunAsync(string tool, JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        if (!_tools.TryGetValue(tool, out var implementation))
            return ToolResult.Error($"Unknown tool '{tool}'. Available tools: {string.Join(", ", _tools.Keys.Order())}.");
        return await implementation.ExecuteAsync(input, context, cancellationToken);
    }
}
