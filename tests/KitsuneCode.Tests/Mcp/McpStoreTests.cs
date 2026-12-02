using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Mcp;

/// <summary>What <see cref="McpStore"/> writes to <c>mcp.json</c>, and what it refuses.</summary>
public class McpStoreTests
{
    private const string Lua = """{ "servers": { "lua": { "type": "stdio", "command": "kitsune", "args": ["--mcp"], "env": { "A": "b" } } } }""";

    [Fact]
    public void Added_servers_load_back_with_what_was_given_and_the_defaults_for_the_rest()
    {
        using var dir = new TempDir();
        var paths = Home(dir);
        var store = new McpStore(paths);

        store.AddServer("lua", new McpServerConfig { Type = McpTransport.Stdio, Command = "kitsune", Args = ["--mcp", "a b"] });
        store.AddServer("web", new McpServerConfig { Type = McpTransport.Http, Url = "http://127.0.0.1:9/mcp" });

        var servers = ConfigLoader.Load(paths).Mcp.Servers;
        Assert.Equal(["lua", "web"], servers.Keys.Order());
        Assert.Equal("kitsune", servers["lua"].Command);
        Assert.Equal(["--mcp", "a b"], servers["lua"].Args);
        Assert.Equal(McpTransport.Http, servers["web"].Type);
        Assert.Equal("http://127.0.0.1:9/mcp", servers["web"].Url);
        Assert.Equal(300000, servers["web"].TimeoutMs);
        Assert.DoesNotContain("timeoutMs", File.ReadAllText(paths.McpFile));
    }

    [Fact]
    public void Adding_keeps_the_other_servers_as_they_were()
    {
        using var dir = new TempDir();
        dir.File("mcp.json", Lua);
        var paths = Home(dir);

        new McpStore(paths).AddServer("web", new McpServerConfig { Type = McpTransport.Http, Url = "http://x/mcp" });

        var lua = ConfigLoader.Load(paths).Mcp.Servers["lua"];
        Assert.Equal(("kitsune", "b"), (lua.Command, lua.Env["A"]));
    }

    [Fact]
    public void Removing_a_server_takes_it_out_of_the_file_and_deletes_its_cache_file()
    {
        using var dir = new TempDir();
        dir.File("mcp.json", """{ "servers": { "lua": { "type": "stdio", "command": "k" }, "my.web": { "type": "http", "url": "http://x/mcp" } } }""");
        var paths = Home(dir);
        string cache = dir.File("cache/mcp/my_web.json", "[]");
        string other = dir.File("cache/mcp/lua.json", "[]");

        new McpStore(paths).RemoveServer("my.web");

        Assert.Equal(["lua"], ConfigLoader.Load(paths).Mcp.Servers.Keys);
        Assert.False(File.Exists(cache));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void A_server_with_no_cache_file_can_be_removed()
    {
        using var dir = new TempDir();
        dir.File("mcp.json", Lua);

        new McpStore(Home(dir)).RemoveServer("lua");

        Assert.Empty(ConfigLoader.Load(Home(dir)).Mcp.Servers);
    }

    [Fact]
    public void A_cache_file_that_cant_be_deleted_does_not_fail_the_remove_and_is_logged()
    {
        OnlyOn.Windows();
        using var dir = new TempDir();
        dir.File("mcp.json", Lua);
        string cache = dir.File("cache/mcp/lua.json", "[]");
        var log = new KitsuneCode.Core.Logging.FileLog(dir.Combine("log.txt"));

        using (new FileStream(cache, FileMode.Open, FileAccess.Read, FileShare.Read)) // deleting a file someone holds open fails
        {
            new McpStore(Home(dir), log).RemoveServer("lua");
        }

        Assert.Empty(ConfigLoader.Load(Home(dir)).Mcp.Servers);
        Assert.Contains("mcp lua: removed, but its tool cache could not be deleted", File.ReadAllText(dir.Combine("log.txt")));
    }

    [Fact]
    public void A_tool_is_disabled_and_enabled_again_and_the_key_goes_when_no_tool_is_disabled()
    {
        using var dir = new TempDir();
        dir.File("mcp.json", Lua);
        var paths = Home(dir);
        var store = new McpStore(paths);

        store.SetToolDisabled("lua", "run_lua", true);
        store.SetToolDisabled("lua", "sqlite.query", true);
        store.SetToolDisabled("lua", "run_lua", true);
        Assert.Equal(["run_lua", "sqlite.query"], ConfigLoader.Load(paths).Mcp.Servers["lua"].DisabledTools);

        store.SetToolDisabled("lua", "run_lua", false);
        Assert.Equal(["sqlite.query"], ConfigLoader.Load(paths).Mcp.Servers["lua"].DisabledTools);

        store.SetToolDisabled("lua", "sqlite.query", false);
        Assert.Empty(ConfigLoader.Load(paths).Mcp.Servers["lua"].DisabledTools);
        Assert.DoesNotContain("disabledTools", File.ReadAllText(paths.McpFile));
    }

    [Fact]
    public void A_name_that_exists_or_doesnt_and_a_name_whose_tools_would_clash_are_refused()
    {
        using var dir = new TempDir();
        dir.File("mcp.json", """{ "servers": { "my.web": { "type": "http", "url": "http://x/mcp" } } }""");
        var store = new McpStore(Home(dir));
        var stdio = new McpServerConfig { Type = McpTransport.Stdio, Command = "k" };

        Assert.Contains("exists already", Assert.Throws<McpStoreException>(() => store.AddServer("my.web", stdio)).Message);
        Assert.Contains("too close to 'my.web'", Assert.Throws<McpStoreException>(() => store.AddServer("my_web", stdio)).Message);
        Assert.Contains("differ at most in case", Assert.Throws<McpStoreException>(() => store.AddServer("My.Web", stdio)).Message);
        Assert.Contains("needs a name", Assert.Throws<McpStoreException>(() => store.AddServer(" ", stdio)).Message);
        Assert.Equal("No MCP server named 'nope'.", Assert.Throws<McpStoreException>(() => store.RemoveServer("nope")).Message);
        Assert.Equal("No MCP server named 'nope'.", Assert.Throws<McpStoreException>(() => store.SetToolDisabled("nope", "t", true)).Message);
    }

    [Fact]
    public void A_stdio_server_without_a_command_and_an_http_server_without_a_url_are_refused()
    {
        using var dir = new TempDir();
        var store = new McpStore(Home(dir));

        Assert.Equal("command is required for a stdio server.", Assert.Throws<McpStoreException>(() => store.AddServer("a", new McpServerConfig { Type = McpTransport.Stdio })).Message);
        Assert.Equal("url must be an absolute URL for an http server.", Assert.Throws<McpStoreException>(() => store.AddServer("b", new McpServerConfig { Type = McpTransport.Http, Url = "x" })).Message);
        Assert.False(File.Exists(Home(dir).McpFile));
    }

    [Fact]
    public void Every_change_to_a_jsonc_file_or_a_json_with_comments_is_refused_and_changes_nothing()
    {
        foreach (var (name, content, message) in new[]
        {
            ("mcp.jsonc", Lua, "mcp.jsonc has comments: edit it by hand, or rename it to .json to manage it here"),
            ("mcp.json", "// mine\n" + Lua, "mcp.json has comments that a change here would lose: edit it by hand, or rename it to .jsonc"),
        })
        {
            using var dir = new TempDir();
            string file = dir.File(name, content);
            string cache = dir.File("cache/mcp/lua.json", "[]");
            var store = new McpStore(Home(dir));

            Assert.Equal(message, Assert.Throws<McpStoreException>(() => store.AddServer("web", new McpServerConfig { Type = McpTransport.Http, Url = "http://x/mcp" })).Message);
            Assert.Equal(message, Assert.Throws<McpStoreException>(() => store.RemoveServer("lua")).Message);
            Assert.Equal(message, Assert.Throws<McpStoreException>(() => store.SetToolDisabled("lua", "t", true)).Message);

            Assert.Equal(content, File.ReadAllText(file));
            Assert.True(File.Exists(cache));
        }
    }

    private static KitsunePaths Home(TempDir dir) => new(dir.Path);
}
