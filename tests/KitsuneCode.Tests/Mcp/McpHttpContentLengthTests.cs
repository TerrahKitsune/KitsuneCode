using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;

namespace KitsuneCode.Tests.Mcp;

/// <summary>
/// An HTTP MCP server that, like mGBA's, only reads request bodies sent with a Content-Length (chunked bodies get no
/// JSON-RPC reply). KitsuneCode must still connect and call its tools.
/// </summary>
public class McpHttpContentLengthTests
{
    [Fact]
    public async Task Requests_carry_a_content_length()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var chunked = 0;
        using var stop = new CancellationTokenSource();
        var server = Task.Run(
            async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await listener.AcceptTcpClientAsync(stop.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    _ = Task.Run(() => Serve(client, () => Interlocked.Increment(ref chunked)), TestContext.Current.CancellationToken);
                }
            },
            TestContext.Current.CancellationToken);
        try
        {
            using var dir = new TempDir();
            var config = new McpConfig { Servers = { ["strict"] = new() { Type = McpTransport.Http, Url = $"http://127.0.0.1:{port}/mcp", TimeoutMs = 10000 } } };
            await using var servers = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")));
            var notices = new List<string>();
            await servers.EnsureConnectedAsync(JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__strict__*": "allow" } }""", ConfigLoader.JsonOptions)!, notices.Add, CancellationToken.None);
            Assert.Empty(notices);
            var tool = Assert.Single(servers.Tools);
            var result = await tool.ExecuteAsync(default, new Core.Tools.ToolContext { SessionId = "s", WorkingFolder = dir.Path, SessionLogDir = dir.Path, CallId = "c" }, CancellationToken.None);
            Assert.Equal("pong", result.Output);
            Assert.Equal(0, chunked);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            await server;
        }
    }

    private static async Task Serve(TcpClient client, Action sawChunked)
    {
        using (client)
        {
            var stream = client.GetStream();
            var reader = new StreamReader(stream, Encoding.ASCII);
            while (true)
            {
                string? requestLine = await reader.ReadLineAsync();
                if (string.IsNullOrEmpty(requestLine))
                {
                    return;
                }

                int length = -1;
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        length = int.Parse(line[15..].Trim());
                    }

                    if (line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase))
                    {
                        sawChunked();
                    }
                }
                if (requestLine.StartsWith("GET") || requestLine.StartsWith("DELETE"))
                {
                    await Write(stream, "405 Method Not Allowed", null);
                    continue;
                }
                if (length < 0)
                {
                    return; // a chunked body: never answered, as mGBA's server does
                }

                var buffer = new char[length];
                int read = 0;
                while (read < length)
                {
                    read += await reader.ReadAsync(buffer.AsMemory(read));
                }

                var request = JsonNode.Parse(new string(buffer))!;
                if (request["id"] is not { } id)
                {
                    await Write(stream, "202 Accepted", null);
                    continue;
                }
                JsonNode reply = (string?)request["method"] switch
                {
                    "initialize" => new JsonObject { ["protocolVersion"] = "2025-11-25", ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() }, ["serverInfo"] = new JsonObject { ["name"] = "strict", ["version"] = "1" } },
                    "tools/list" => new JsonObject { ["tools"] = new JsonArray(new JsonObject { ["name"] = "ping", ["description"] = "Pings.", ["inputSchema"] = new JsonObject { ["type"] = "object" } }) },
                    "tools/call" => new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "pong" }) },
                    _ => null!,
                };
                var body = reply is null
                    ? new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "method not found" } }
                    : new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = reply };
                await Write(stream, "200 OK", body.ToJsonString());
            }
        }
    }

    private static async Task Write(NetworkStream stream, string status, string? json)
    {
        var bytes = json is null ? [] : Encoding.UTF8.GetBytes(json);
        var head = $"HTTP/1.1 {status}\r\nContent-Length: {bytes.Length}\r\nConnection: keep-alive\r\n" + (json is null ? string.Empty : "Content-Type: application/json; charset=utf-8\r\n") + "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(bytes);
    }
}
