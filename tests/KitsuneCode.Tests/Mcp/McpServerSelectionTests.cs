using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Mcp;

namespace KitsuneCode.Tests.Mcp;

/// <summary>Which MCP servers an agent's tools map makes the session connect, and what a failure says.</summary>
public class McpServerSelectionTests
{
    [Theory]
    [InlineData("""{ "mcp__*__get_*": "allow" }""", new[] { "alpha", "beta" })]
    [InlineData("""{ "mcp__al*__get_*": "allow" }""", new[] { "alpha" })]
    [InlineData("""{ "mcp__beta__*": "allow" }""", new[] { "beta" })]
    [InlineData("""{ "mcp__*": "allow" }""", new[] { "alpha", "beta" })]
    [InlineData("""{ "*": "allow" }""", new[] { "alpha", "beta" })]
    [InlineData("""{ "*__get_*": "allow" }""", new[] { "alpha", "beta" })]
    [InlineData("""{ "foo*": "allow" }""", new string[0])]
    [InlineData("""{ "read": "allow", "mcp__gamma__x": "allow" }""", new string[0])]
    [InlineData("""{ "mcp__*__get_*": "deny" }""", new string[0])]
    [InlineData("""{ "mcp__alpha__*": "deny", "mcp__beta__*": "ask" }""", new[] { "beta" })]
    [InlineData("""{ "mcp__alpha__*": "off", "mcp__alpha__get": "allow", "mcp__*": "allow" }""", new[] { "beta" })]
    public async Task A_tools_key_connects_the_servers_it_can_match(string tools, string[] expected)
    {
        using var dir = new TempDir();
        await using var servers = Servers(dir, "alpha", "beta");
        await servers.EnsureConnectedAsync(Agent(tools), _ => { }, CancellationToken.None);
        var attempted = servers.Status().Where(s => s.State != McpServerState.NotStarted).Select(s => s.Name).Order();
        Assert.Equal(expected, attempted);
    }

    [Fact]
    public async Task A_bad_url_error_names_the_reference_not_the_filled_in_secret()
    {
        const string Variable = "KC_TEST_MCP_URL_SECRET";
        Environment.SetEnvironmentVariable(Variable, "sk-live-12345 not a url");
        try
        {
            using var dir = new TempDir();
            var config = new McpConfig { Servers = { ["web"] = new() { Type = McpTransport.Http, Url = $"{{env:{Variable}}}" } } };
            await using var servers = new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")));
            await servers.EnsureConnectedAsync(Agent("""{ "mcp__web__*": "allow" }"""), _ => { }, CancellationToken.None);
            var status = servers.Status().Single();
            Assert.Equal(McpServerState.Failed, status.State);
            Assert.Contains($"{{env:{Variable}}}", status.Error);
            Assert.DoesNotContain("sk-live", status.Error);
            Assert.DoesNotContain("sk-live", File.ReadAllText(dir.Combine("log.txt")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, null);
        }
    }

    private static AgentConfig Agent(string tools) =>
        JsonSerializer.Deserialize<AgentConfig>($$"""{ "name": "a", "tools": {{tools}} }""", ConfigLoader.JsonOptions)!;

    private static McpServers Servers(TempDir dir, params string[] names)
    {
        var config = new McpConfig();
        foreach (var name in names)
        {
            config.Servers[name] = new() { Type = McpTransport.Stdio, Command = dir.Combine("missing.exe"), TimeoutMs = 5000 };
        }

        return new McpServers(config, dir.Path, new FixedElicitationAnswer("decline"), new FileLog(dir.Combine("log.txt")));
    }
}
