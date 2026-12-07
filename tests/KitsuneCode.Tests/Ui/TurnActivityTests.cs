using System.Text.Json;
using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Events;

namespace KitsuneCode.Tests.Ui;

/// <summary>What the state line says a running turn is doing.</summary>
public class TurnActivityTests
{
    private static readonly JsonElement NoInput = JsonDocument.Parse("{}").RootElement;

    [Fact]
    public void A_turn_is_thinking_then_writing_then_running_its_tool_and_waits_in_between()
    {
        var activity = new TurnActivity();
        Assert.Equal("Working…", activity.Text);

        Assert.True(activity.Apply(new ReasoningDelta("hm")));
        Assert.Equal("Thinking…", activity.Text);
        Assert.False(activity.Apply(new ReasoningDelta("more")));

        Assert.True(activity.Apply(new TextDelta("I will")));
        Assert.Equal("Writing…", activity.Text);

        Assert.True(activity.Apply(Started("c1", "bash")));
        Assert.Equal("Running bash…", activity.Text);

        Assert.True(activity.Apply(Finished("c1", "bash")));
        Assert.Equal("Working…", activity.Text);
    }

    [Fact]
    public void A_review_shows_as_reviewing_and_the_next_round_goes_back_to_working()
    {
        var activity = new TurnActivity();

        Assert.True(activity.Apply(new ReviewStarted("review_1", "X works")));
        Assert.Equal("Reviewing…", activity.Text);

        Assert.True(activity.Apply(new UserMessage("Review of \"X works\": incomplete: no", [], true, "review")));
        Assert.Equal("Working…", activity.Text);
    }

    [Fact]
    public void Several_tools_at_once_are_counted_and_the_last_one_left_is_named()
    {
        var activity = new TurnActivity();
        activity.Apply(Started("c1", "read"));
        activity.Apply(Started("c2", "grep"));
        Assert.Equal("Running 2 tools…", activity.Text);

        activity.Apply(Finished("c1", "read"));
        Assert.Equal("Running grep…", activity.Text);
    }

    [Fact]
    public void A_retry_shows_until_the_turn_does_something_again_and_a_reset_starts_over()
    {
        var activity = new TurnActivity();
        activity.Apply(new RunError("Retrying in 2 s: the server was busy", Retryable: true));
        Assert.Equal("Retrying in", activity.Text);

        activity.Apply(new ReasoningDelta("back"));
        Assert.Equal("Thinking…", activity.Text);

        Assert.False(activity.Apply(new RunError("gone", Retryable: false)));
        activity.Apply(Started("c1", "bash"));
        activity.Reset();
        Assert.Equal("Working…", activity.Text);
        activity.Apply(Started("c2", "read"));
        Assert.Equal("Running read…", activity.Text);
    }

    private static ToolStarted Started(string call, string tool) => new(call, tool, NoInput);

    private static ToolFinished Finished(string call, string tool) => new(call, tool, "ok", string.Empty, false, 1);
}
