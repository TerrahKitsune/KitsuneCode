using System.Text.Json;
using KitsuneCode.Core.Providers;

namespace KitsuneCode.Core.Tools;

/// <summary>The tools one agent offers the model, and how a call to one is run.</summary>
public class ToolBox(Func<IEnumerable<ITool>> tools)
{
    public ToolBox(IEnumerable<ITool> tools)
        : this(() => tools)
    {
    }

    /// <summary>Every tool the box holds, whether its agent offers it or not.</summary>
    public IEnumerable<ITool> Available => tools();

    public IReadOnlyList<ToolDefinition> Definitions =>
        [.. Offered.Select(t => new ToolDefinition(t.Name, t.Description, t.Parameters))];

    /// <summary>The tools on offer now; an MCP server can add some while the session runs.</summary>
    protected virtual IEnumerable<ITool> Offered => tools();

    /// <summary>Gets the tools ready before a run (connects MCP servers).</summary>
    public virtual Task PrepareAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public virtual async Task<ToolResult> RunAsync(string tool, JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        var implementation = Find(tool);
        if (implementation is null)
        {
            return ToolResult.Error($"Unknown tool '{tool}'. Available tools: {string.Join(", ", Offered.Select(t => t.Name).Order())}.");
        }

        return await implementation.ExecuteAsync(input, context, cancellationToken);
    }

    protected ITool? Find(string tool) => Offered.FirstOrDefault(t => t.Name == tool);
}
