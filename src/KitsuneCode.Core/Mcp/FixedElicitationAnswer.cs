using ModelContextProtocol.Protocol;

namespace KitsuneCode.Core.Mcp;

/// <summary>Headless: answers every elicitation at once with a fixed action (decline by default).</summary>
public sealed class FixedElicitationAnswer(string action) : IElicitationHandler
{
    public ValueTask<ElicitResult> ElicitAsync(string server, ElicitRequestParams request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new ElicitResult { Action = action });
}
