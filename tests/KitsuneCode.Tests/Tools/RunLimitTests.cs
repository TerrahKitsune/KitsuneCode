using KitsuneCode.Core.Config;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Tools;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Tools;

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

        h.Provider.Reply(
            new ToolCallBegun(0, "a", "glob"),
            new ToolCallArguments(0, """{"pattern":"*"}"""),
            new ToolCallBegun(1, "b", "glob"),
            new ToolCallArguments(1, """{"pattern":"*.y"}"""),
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
