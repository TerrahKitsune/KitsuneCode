using System.Net;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Core.Mcp;

/// <summary>One MCP tool. Its result text is the concatenated text content; other content is named in brackets.</summary>
internal sealed class McpTool(McpServers owner, McpConnection server, McpReportedTool tool, string name) : IMaybeUnavailableTool
{
    public string Name { get; } = name;

    public string Description => tool.Description ?? string.Empty;

    public JsonElement Parameters => tool.InputSchema;

    public McpReportedTool Reported => tool;

    public string? Unavailable
    {
        get
        {
            if (server.Config.DisabledTools.Contains(tool.Name))
            {
                return $"{Name} was disabled by the user; don't call it again this session.";
            }

            return server.State == McpServerState.Disconnected ? server.Offline(Name) : null;
        }
    }

    public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        var arguments = input.ValueKind == JsonValueKind.Object
            ? input.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone())
            : [];

        // A command that wraps this tool reaches it without the tool box's check.
        if (Unavailable is { } refused)
        {
            return ToolResult.Error(refused);
        }

        // A server that is not up is started and the call runs on it: one that was never started says nothing about it, one that
        // had stopped does. A call that is already on its way is never repeated: it may have run.
        string? note = null;
        if (!server.IsUp)
        {
            bool hadStopped = server.State != McpServerState.NotStarted;
            if (await owner.StartForACallAsync(server, Name, cancellationToken) is { } why)
            {
                return ToolResult.Error(why);
            }

            note = hadStopped ? $"(MCP server {server.Name} had stopped and was started again for this call.)\n" : null;
        }

        CallToolResult result;
        McpClient? used = null;
        for (int attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            server.StartClock(timeout);
            try
            {
                used = server.Client;
                result = await server.Client!.CallToolAsync(tool.Name, arguments, cancellationToken: timeout.Token);
                break;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return ToolResult.Error($"{Name} gave no answer within {server.Config.TimeoutMs} ms.");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                if (await EndedTheServerAsync())
                {
                    owner.MarkStopped(server, "the server process exited during a call");
                    return ToolResult.Error($"{Name} ended the MCP server {server.Name} (it exited during the call: {e.Message}). The call was not repeated; the server starts again on the next call.");
                }

                // An http server that refuses the connection, has lost the session or wants a new sign-in never saw the call: reconnect
                // (signing in again if need be) and send it once more.
                if (attempt == 1 && server.Config.Type == McpTransport.Http && (NeverReachedTheServer(e) || server.SignInOutcome == McpSignInOutcome.NotHere))
                {
                    if (await owner.StartForACallAsync(server, Name, cancellationToken, used) is { } why)
                    {
                        return ToolResult.Error(why);
                    }

                    note = $"(MCP server {server.Name} had lost its connection and was reconnected for this call.)\n";
                    continue;
                }

                return ToolResult.Error($"{Name} failed: {e.Message}");
            }
            finally
            {
                server.StopClock(timeout);
            }
        }

        var (text, images) = McpToolContent.Read(result.Content, context);
        return new ToolResult(note + text, result.IsError == true) { Images = images };
    }

    /// <summary>Refused connection or an unknown session: the request was never processed, so sending it again can't repeat it.</summary>
    private static bool NeverReachedTheServer(Exception e) => IsRefusedOrUnknown(e) || IsRefusedOrUnknown(e.InnerException);

    private static bool IsRefusedOrUnknown(Exception? e) =>
        e is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } or HttpRequestException { StatusCode: HttpStatusCode.NotFound };

    /// <summary>A stdio server whose process ended while a call was on it (the client's completion follows the failed call by a moment).</summary>
    private async Task<bool> EndedTheServerAsync()
    {
        if (server.Config.Type != McpTransport.Stdio || server.Client is not { } client)
        {
            return false;
        }

        return await Task.WhenAny(client.Completion, Task.Delay(1000)) == client.Completion;
    }
}
