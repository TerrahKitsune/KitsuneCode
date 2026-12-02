using KitsuneCode.Cli.Headless;
using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Events;

namespace KitsuneCode.Tests.Cli;

/// <summary>The options of <c>kc run</c> and <c>kc</c>, and where the headless sink puts what.</summary>
public class CommandLineTests
{
    [Fact]
    public void Run_options_default_to_a_new_session_in_the_current_folder_with_the_agents_own_limits()
    {
        var options = RunOptions.Parse([]);
        Assert.Null(options.Agent);
        Assert.Null(options.Model);
        Assert.Null(options.Resume);
        Assert.Equal(Directory.GetCurrentDirectory(), options.Cwd);
        Assert.Equal("decline", options.Elicitation);
        Assert.False(options.Interactive);
        Assert.Null(options.IdleTimeout);
        Assert.Null(options.Limits.MaxSteps);
    }

    [Fact]
    public void Run_options_take_every_flag_together()
    {
        using var dir = new TempDir();
        var options = RunOptions.Parse([
            "--agent", "plan", "--model", "m", "--session", "ses_1", "--cwd", dir.Path, "--max-wall-time", "90s",
            "--max-tool-calls", "7", "--max-steps", "3", "--elicitation", "cancel", "--cli-interactive", "--idle-timeout", "2h"
        ]);
        Assert.Equal(("plan", "m", "ses_1", dir.Path, "cancel", true), (options.Agent, options.Model, options.Resume, options.Cwd, options.Elicitation, options.Interactive));
        Assert.Equal((TimeSpan.FromSeconds(90), 7, 3), (options.Limits.MaxWallTime, options.Limits.MaxToolCalls, options.Limits.MaxSteps));
        Assert.Equal(TimeSpan.FromHours(2), options.IdleTimeout);
    }

    [Fact]
    public void Continue_means_the_latest_session()
    {
        Assert.Equal(RunOptions.Latest, RunOptions.Parse(["--continue"]).Resume);
    }

    [Theory]
    [InlineData("--session", "a", "--continue")]
    [InlineData("--continue", "--session", "a")]
    public void Session_and_continue_exclude_each_other(params string[] args) =>
        Assert.Contains("not both", Assert.Throws<UsageException>(() => RunOptions.Parse(args)).Message);

    [Theory]
    [InlineData("--idle-timeout", "5m")]
    public void An_idle_timeout_needs_the_interactive_mode(params string[] args) =>
        Assert.Contains("--cli-interactive", Assert.Throws<UsageException>(() => RunOptions.Parse(args)).Message);

    [Theory]
    [InlineData("--max-steps", "0")]
    [InlineData("--max-steps", "x")]
    [InlineData("--max-tool-calls", "-1")]
    [InlineData("--max-wall-time", "soon")]
    [InlineData("--elicitation", "accept")]
    [InlineData("--agent")]
    [InlineData("--nope")]
    public void Bad_run_options_are_usage_errors(params string[] args) =>
        Assert.Throws<UsageException>(() => RunOptions.Parse(args));

    [Fact]
    public void Full_screen_options_take_an_agent_file_a_model_and_a_driver()
    {
        var options = FullScreen.Options.Parse(["--agent", "x.json", "--model", "m", "--driver", "ansi", "--session", "ses_1"]);
        Assert.Equal(("ses_1", "x.json", "m", "ansi", false), (options.Session, options.Agent, options.Model, options.Driver, options.ResumeLatest));
        Assert.True(FullScreen.Options.Parse(["--continue"]).ResumeLatest);
    }

    [Theory]
    [InlineData("--session", "a", "--continue")]
    [InlineData("--session")]
    [InlineData("--session", "--agent", "x")]
    [InlineData("run")]
    public void Bad_full_screen_options_are_usage_errors(params string[] args) =>
        Assert.Throws<UsageException>(() => FullScreen.Options.Parse(args));

    [Fact]
    public void The_json_lines_sink_sends_notices_to_stderr_and_everything_else_to_stdout()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var sink = new JsonLinesSink(stdout, stderr);
        sink.Emit(new Notice("heads up"));
        sink.Emit(new TextDelta("hello"));

        Assert.Equal("heads up", stderr.ToString().TrimEnd());
        string line = Assert.Single(stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("hello", line);
        Assert.DoesNotContain("heads up", stdout.ToString());
    }

    [Fact]
    public async Task Kc_send_takes_text_that_starts_with_dashes_after_a_double_dash()
    {
        using var dir = new TempDir();
        string profile = Directory.CreateDirectory(dir.Combine("profile")).FullName;

        var plain = await KcProcess.RunWithErrorsAsync(profile, null, "send", "ses_none", "--hello");
        var after = await KcProcess.RunWithErrorsAsync(profile, null, "send", "ses_none", "--", "--hello", "--json");

        Assert.Equal(2, plain.Exit);
        Assert.Contains("unknown argument --hello", plain.Error);
        Assert.Equal(1, after.Exit);
        Assert.Contains("No session ses_none", after.Error);
    }
}
