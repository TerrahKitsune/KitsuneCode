using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;
using Terminal.Gui.App;
using Terminal.Gui.Views;

namespace KitsuneCode.Tests.Mcp;

/// <summary>Closing a session disposes its MCP servers on the UI thread; that must not wait for the UI thread itself.</summary>
[Collection("ui")]
public class McpDisposeTests
{
    [Fact]
    public async Task Disposing_a_connected_server_on_the_ui_thread_does_not_deadlock()
    {
        OnlyOn.Terminal();
        using var dir = new TempDir();
        await using var fake = new McpSessionTagsTests.FakeServer(TestContext.Current.CancellationToken);
        var config = new McpConfig { Servers = { ["fake"] = new() { Type = McpTransport.Stdio, Command = "unused" } } };
        var servers = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt"))) { TransportFactory = _ => fake.Transport };
        var agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__fake__*": "allow" } }""", ConfigLoader.JsonOptions)!;
        await servers.EnsureConnectedAsync(agent, _ => { }, TestContext.Current.CancellationToken);
        Assert.Equal(McpServerState.Connected, servers.Status().Single().State);

        bool disposed = false;
        var ui = new Thread(() =>
        {
            using IApplication app = Application.Create();
            app.Init(null);
            using var host = new Window();
            app.AddTimeout(TimeSpan.FromMilliseconds(100), () =>
            {
                // What AgentSession.Dispose does when the user opens another session.
                app.Invoke(() =>
                {
                    ((IDisposable)new SyncDispose(servers)).Dispose();
                    disposed = true;
                    app.RequestStop();
                });
                return false;
            });
            app.Run(host);
        }) { IsBackground = true };
        ui.Start();
        Assert.True(ui.Join(TimeSpan.FromSeconds(15)), "disposing the MCP servers on the UI thread never finished");
        Assert.True(disposed);
    }

    private sealed class SyncDispose(McpServers servers) : IDisposable
    {
        public void Dispose() => servers.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
