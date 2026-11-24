using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Tests.Tools;

/// <summary>Spellings of a command that must meet the same rule, the same outside-path check and the same prompt as the plain one.</summary>
public class BashBypassTests
{
    const string Work = @"C:\Users\Terrah\Desktop";
    const string Temp = @"C:\Users\Terrah\AppData\Local\Temp\";

    static bool Flags(string command, ShellKind shell)
    {
        var scan = BashPathGuard.Scan(command, Work, Temp, shell);
        return scan.Outside.Count + scan.Unresolvable.Count > 0;
    }

    [Theory]
    [InlineData("rm -rf \"/\"")]
    [InlineData("find \"/\" -name id_rsa")]
    [InlineData("cat /etc/pass[w]d\"\"")]
    [InlineData("cat</etc/passwd")]
    [InlineData("/c/Users/me/Downloads/evil.sh")]
    [InlineData("cat $APPDATA/x")]
    [InlineData("cd $APPDATA && rm -rf *")]
    [InlineData("x=/c/Users/me/.ssh/id_rsa; cat $x")]
    [InlineData("dd if=/dev/zero of=/c/Users/me/file")]
    [InlineData("tar -C/ -xf a.tar")]
    [InlineData("curl -o/c/Users/me/.bashrc http://example.com/x")]
    [InlineData(@"cat \/etc/passwd")]
    [InlineData("cat {/etc/passwd,}")]
    [InlineData("cat $'/etc/passwd'")]
    [InlineData(@"echo \' > $APPDATA/y")]
    [InlineData("cat ~root/.ssh/id_rsa")]
    public void Bash_spellings_of_an_outside_path_are_found(string command)
    {
        OnlyOn.Windows();
        Assert.True(Flags(command, ShellKind.Bash), command);
    }

    [Theory]
    [InlineData(@"Get-Content $env:APPDATA\x")]
    [InlineData(@"Get-Content \Users\me\.ssh\id_rsa")]
    [InlineData(@"cd..; Remove-Item -Recurse *")]
    [InlineData(@"[IO.File]::ReadAllText('C:\Users\me\.ssh\id_rsa')")]
    public void PowerShell_spellings_of_an_outside_path_are_found(string command)
    {
        OnlyOn.Windows();
        Assert.True(Flags(command, ShellKind.PowerShell), command);
    }

    [Theory]
    [InlineData("ls src/x")]
    [InlineData("echo $x")]
    [InlineData("grep -rn foo src > out.txt")]
    [InlineData("cat <input.txt")]
    [InlineData("git log --format=%H")]
    [InlineData("sed -e 's/a/b/' list.txt")]
    public void Ordinary_commands_in_the_folder_are_not_flagged(string command)
    {
        OnlyOn.Windows();
        Assert.False(Flags(command, ShellKind.Bash), command);
    }

    static ToolPermission Rule(string json) => JsonSerializer.Deserialize<ToolPermission>(json, ConfigLoader.JsonOptions)!;

    [Theory]
    [InlineData("rm -rf src")]
    [InlineData("command rm -rf src")]
    [InlineData("\"rm\" -rf src")]
    [InlineData("rm\t-rf src")]
    [InlineData("\\rm -rf src")]
    [InlineData("env rm -rf src")]
    [InlineData("X=1 rm -rf src")]
    [InlineData("/usr/bin/rm -rf src")]
    [InlineData("if true; then rm -rf src; fi")]
    public void A_deny_pattern_holds_for_every_spelling_of_the_command(string command) =>
        Assert.Equal(Permission.Deny, PermissionRules.Decide(Rule("""{ "default": "allow", "deny": ["rm *"] }"""), command));

    [Theory]
    [InlineData("git push origin main")]
    [InlineData("git -C . push origin main")]
    [InlineData("git -c user.name=x push origin main")]
    [InlineData("git --no-pager push origin main")]
    public void A_git_deny_pattern_skips_git_global_options(string command) =>
        Assert.Equal(Permission.Deny, PermissionRules.Decide(Rule("""{ "default": "allow", "deny": ["git push*"] }"""), command));

    [Fact]
    public void An_allow_pattern_for_one_command_does_not_allow_another_behind_the_same_spelling()
    {
        var rule = Rule("""{ "default": "ask", "allow": ["git status*"] }""");
        Assert.Equal(Permission.Allow, PermissionRules.Decide(rule, "git -C . status"));
        Assert.Equal(Permission.Ask, PermissionRules.Decide(rule, "git -C . push"));
    }

    [Theory]
    [InlineData("Get-ChildItem (Remove-Item -Recurse -Force src)")]
    [InlineData("Get-ChildItem | ForEach-Object { Remove-Item $_ }")]
    [InlineData("Get-ChildItem $(Remove-Item -Recurse src)")]
    public void A_PowerShell_allow_pattern_does_not_cover_a_nested_command(string command) =>
        Assert.Equal(Permission.Ask, PermissionRules.Decide(Rule("""{ "default": "ask", "allow": ["Get-ChildItem*", "ForEach-Object*"] }"""), command, powershell: true));

    [Fact]
    public void A_remembered_PowerShell_script_block_is_remembered_by_what_runs_in_it()
    {
        Assert.Equal(["get-childitem*", "foreach-object*", "$_.name*"], PermissionRules.Prefixes("Get-ChildItem | ForEach-Object { $_.Name }", powershell: true));
    }

    [Theory]
    [InlineData("\"rm\" -rf x", "rm*")]
    [InlineData("then rm -rf x", "rm*")]
    [InlineData("X=1 rm -rf x", "rm*")]
    [InlineData("git -C . push origin", "git push*")]
    public void A_remembered_prefix_is_the_plain_command(string command, string expected) =>
        Assert.Equal(expected, Assert.Single(PermissionRules.Prefixes(command)));

    static AgentConfig Agent(string toolsJson) =>
        JsonSerializer.Deserialize<AgentConfig>($$"""{ "name": "t", "tools": {{toolsJson}}, "externalPaths": "ask", "repeatLimit": 0 }""", ConfigLoader.JsonOptions)!;

    sealed class CountingPrompt(PermissionAnswer answer) : IPermissionPrompt
    {
        public List<PermissionRequest> Asked { get; } = [];
        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken) { Asked.Add(request); return Task.FromResult(answer); }
    }

    static (GatedToolBox Box, ToolContext Context, TempDir Dir) Box(string toolsJson, IPermissionPrompt prompt, SessionPermissions? session = null)
    {
        var agent = Agent(toolsJson);
        var dir = new TempDir();
        var tools = BuiltInTools.Create(agent, ShellDetector.Detect(), new Core.Tools.BuiltIn.FileReadTracker());
        return (new GatedToolBox(agent, tools, session ?? new SessionPermissions(), prompt), new ToolContext { SessionId = "s", WorkingFolder = dir.Path, SessionLogDir = dir.Combine("log"), CallId = "c1" }, dir);
    }

    [Fact]
    public async Task A_redirect_under_an_allow_pattern_asks_because_it_writes_a_file()
    {
        OnlyOn.Windows();
        var prompt = new CountingPrompt(PermissionAnswer.Deny);
        var (box, context, dir) = Box("""{ "bash": { "default": "ask", "allow": ["ls*"] } }""", prompt);
        using (dir)
        {
            Assert.False((await box.RunAsync("bash", JsonSerializer.SerializeToElement(new { command = "ls" }), context, CancellationToken.None)).Denied);
            Assert.Empty(prompt.Asked);
            Assert.True((await box.RunAsync("bash", JsonSerializer.SerializeToElement(new { command = "ls > out.txt" }), context, CancellationToken.None)).Denied);
            Assert.Contains("through a redirect", Assert.Single(prompt.Asked).Reason);
        }
    }

    [Fact]
    public async Task A_remembered_command_does_not_cover_the_same_command_with_a_redirect_into_git()
    {
        OnlyOn.Windows();
        var session = new SessionPermissions();
        var prompt = new CountingPrompt(PermissionAnswer.AlwaysAllow);
        var (box, context, dir) = Box("""{ "bash": "ask" }""", prompt, session);
        using (dir)
        {
            await box.RunAsync("bash", JsonSerializer.SerializeToElement(new { command = "echo hello" }), context, CancellationToken.None);
            await box.RunAsync("bash", JsonSerializer.SerializeToElement(new { command = "echo hello" }), context, CancellationToken.None);
            Assert.Single(prompt.Asked);
            await box.RunAsync("bash", JsonSerializer.SerializeToElement(new { command = "echo x > .git/hooks/pre-commit" }), context, CancellationToken.None);
            Assert.Equal(2, prompt.Asked.Count);
        }
    }

    [Theory]
    [InlineData("write")]
    [InlineData("edit")]
    public async Task A_file_tool_asks_before_it_writes_inside_a_git_folder_even_when_allowed(string tool)
    {
        var prompt = new CountingPrompt(PermissionAnswer.Deny);
        var (box, context, dir) = Box($$"""{ "{{tool}}": "allow", "read": "allow" }""", prompt);
        using (dir)
        {
            Directory.CreateDirectory(dir.Combine(".git"));
            File.WriteAllText(dir.Combine(".git", "config"), "[core]\n");
            var input = tool == "write"
                ? JsonSerializer.SerializeToElement(new { filePath = ".git/config", content = "[core]\n\tfsmonitor = x\n" })
                : JsonSerializer.SerializeToElement(new { filePath = ".git/config", oldString = "[core]", newString = "[core]\n\tfsmonitor = x" });
            var result = await box.RunAsync(tool, input, context, CancellationToken.None);
            Assert.True(result.Denied);
            Assert.Contains(".git", Assert.Single(prompt.Asked).Reason);
            Assert.Equal("[core]\n", File.ReadAllText(dir.Combine(".git", "config")));
        }
    }
}
