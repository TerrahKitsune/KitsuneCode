using System.Diagnostics;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Processes;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Tools;

/// <summary>What the processes a tool starts may know and do: no secrets from the config, and no answering the user's prompts.</summary>
public class ToolProcessTests
{
    sealed class RecordingPrompt(PermissionAnswer answer) : IPermissionPrompt
    {
        public List<PermissionRequest> Asked { get; } = [];
        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken) { Asked.Add(request); return Task.FromResult(answer); }
    }

    [Theory]
    [InlineData("kc answer ses_1 p1 allow")]
    [InlineData("kc agent ses_1 build")]
    [InlineData("kc model ses_1 local")]
    [InlineData("kc effort ses_1 high")]
    [InlineData("kc end ses_1")]
    [InlineData("X=1 kc  answer ses_1 p1 always")]
    [InlineData("\"kc\" answer ses_1 p1 allow")]
    [InlineData("/usr/local/bin/kc answer ses_1 p1 allow")]
    [InlineData("echo hi && kc answer ses_1 p1 allow")]
    public async Task A_command_that_answers_or_switches_a_session_always_asks_even_when_allowed_or_remembered(string command)
    {
        var agent = JsonSerializer.Deserialize<AgentConfig>("""{ "name": "t", "tools": { "bash": { "default": "allow", "allow": ["kc*"] } }, "repeatLimit": 0 }""", ConfigLoader.JsonOptions)!;
        using var dir = new TempDir();
        var prompt = new RecordingPrompt(PermissionAnswer.Deny);
        var session = new SessionPermissions();
        session.AlwaysAllow("bash|kc answer*|"); // remembered by an earlier answer
        var box = new GatedToolBox(agent, BuiltInTools.Create(agent, ShellDetector.Detect(), new Core.Tools.BuiltIn.FileReadTracker()).Where(t => t.Name == "bash"), session, prompt);
        var context = new ToolContext { WorkingFolder = dir.Path, SessionLogDir = dir.Combine("log"), CallId = "c" };
        Assert.True(PermissionRules.ControlsSessions(command));
        var result = await box.RunAsync("bash", JsonSerializer.SerializeToElement(new { command }), context, CancellationToken.None);

        Assert.True(result.Denied);
        Assert.Single(prompt.Asked);
    }

    [Theory]
    [InlineData("kc status ses_1")]
    [InlineData("kc send ses_1 hello")]
    [InlineData("echo kc answer")]
    public void Other_commands_are_not_session_control(string command) =>
        Assert.False(PermissionRules.ControlsSessions(command));

    [Theory]
    [InlineData("answer")]
    [InlineData("agent")]
    [InlineData("model")]
    [InlineData("effort")]
    public async Task The_kc_a_tool_started_refuses_to_answer_or_switch(string command)
    {
        using var profile = new TempDir();
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "kc.dll"), command, "ses_none", "p1", "allow"])
        {
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = profile.Path,
        };
        KcProcess.Isolate(start, profile.Path);
        start.Environment[ToolProcess.Variable] = "1";
        using var kc = Process.Start(start)!;
        string error = await kc.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await kc.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.NotEqual(0, kc.ExitCode);
        Assert.Contains("a process a tool started", error);
    }

    [Fact]
    public void A_variable_named_in_a_command_or_an_embedded_reference_is_not_a_secret_and_stays_and_an_agent_file_gets_the_same_removals()
    {
        const string Provider = "KITSUNECODE_TEST_PROVIDER_KEY", ToolsDir = "KITSUNECODE_TEST_TOOLS_DIR", Embedded = "KITSUNECODE_TEST_EMBEDDED";
        using var h = new SessionHarness(paths =>
        {
            File.WriteAllText(paths.McpFile, $$"""
                { "servers": { "one": { "type": "stdio", "command": "{env:{{ToolsDir}}}/x.exe", "args": ["--dir={env:{{Embedded}}}"] } } }
                """);
            SessionHarness.EditLlama(paths, text => text.Replace("\"baseUrl\": \"http://127.0.0.1:1/v1\"", $"\"baseUrl\": \"http://127.0.0.1:1/v1\", \"apiKey\": \"{{env:{Provider}}}\""));
        });
        var config = h.Services().Config;
        using var dir = new TempDir();
        string file = dir.File("agent.json", """{ "name": "mine" }""");

        var fromFile = AgentFile.Add(config, file, out string name).Agent(name);

        Assert.Contains(Provider, config.Agent("build").EnvRemove);
        Assert.Contains(Provider, fromFile.EnvRemove);
        Assert.DoesNotContain(ToolsDir, config.Agent("build").EnvRemove);
        Assert.DoesNotContain(Embedded, config.Agent("build").EnvRemove);
    }

    [Fact]
    public async Task A_started_process_has_the_marker_and_none_of_the_variables_the_config_reads_secrets_from()
    {
        const string Provider = "KITSUNECODE_TEST_PROVIDER_KEY", Server = "KITSUNECODE_TEST_SERVER_TOKEN", Header = "KITSUNECODE_TEST_HEADER_TOKEN";
        using var h = new SessionHarness(paths =>
        {
            File.WriteAllText(paths.McpFile, $$"""
                { "servers": {
                    "one": { "type": "stdio", "command": "x", "env": { "TOKEN": "{env:{{Server}}}" } },
                    "two": { "type": "http", "url": "https://example.com/mcp", "headers": { "Authorization": "{env:{{Header}}}" } } } }
                """);
            SessionHarness.EditLlama(paths, text => text.Replace("\"baseUrl\": \"http://127.0.0.1:1/v1\"", $"\"baseUrl\": \"http://127.0.0.1:1/v1\", \"apiKey\": \"{{env:{Provider}}}\""));
        });
        var agent = h.Services().Config.Agent("build");
        Assert.Contains(Provider, agent.EnvRemove);
        Assert.Contains(Server, agent.EnvRemove);
        Assert.Contains(Header, agent.EnvRemove);

        foreach (var name in new[] { Provider, Server, Header }) Environment.SetEnvironmentVariable(name, "not-for-children");
        try
        {
            var bash = BuiltInTools.Create(agent, ShellDetector.Detect(), new Core.Tools.BuiltIn.FileReadTracker()).Single(t => t.Name == "bash");
            var context = new ToolContext { WorkingFolder = h.Folder, SessionLogDir = Path.Combine(h.Dir, "log"), CallId = "c" };
            string command = $"echo \"[${Provider}][${Server}][${Header}][${ToolProcess.Variable}]\"";
            var result = await bash.ExecuteAsync(JsonSerializer.SerializeToElement(new { command }), context, CancellationToken.None);

            Assert.Contains("[][][][1]", result.Output);
        }
        finally
        {
            foreach (var name in new[] { Provider, Server, Header }) Environment.SetEnvironmentVariable(name, null);
        }
    }
}
