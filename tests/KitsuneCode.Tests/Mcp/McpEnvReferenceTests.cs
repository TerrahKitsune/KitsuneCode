using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;

namespace KitsuneCode.Tests.Mcp;

/// <summary>{env:} references in mcp.json.</summary>
public class McpEnvReferenceTests
{
    [Fact]
    public async Task A_server_with_an_unset_variable_is_not_started_and_the_failure_names_the_variable()
    {
        using var dir = new TempDir();
        var config = new McpConfig { Servers = { ["game"] = new() { Type = McpTransport.Http, Url = "http://127.0.0.1:{env:KC_T_MISSING_PORT}/mcp", TimeoutMs = 5000 } } };
        var validated = JsonSerializer.Serialize(config, ConfigLoader.JsonOptions);
        Assert.Contains("{env:KC_T_MISSING_PORT}", validated);
        await using var servers = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")));
        var notices = new List<string>();
        var agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "a", "tools": { "mcp__game__*": "allow" } }""", ConfigLoader.JsonOptions)!;
        await servers.EnsureConnectedAsync(agent, notices.Add, CancellationToken.None);
        var status = servers.Status().Single();
        Assert.Equal(McpServerState.Failed, status.State);
        Assert.Contains("KC_T_MISSING_PORT", status.Error);
        Assert.Contains("KC_T_MISSING_PORT", Assert.Single(notices));
    }
}
