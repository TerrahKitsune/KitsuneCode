using System.Diagnostics;
using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;

namespace KitsuneCode.Tests.Agent;

/// <summary>The model's speed in output tokens a second: of the last finished call, and of a reply while it streams.</summary>
public class OutputSpeedTests
{
    [Fact]
    public void A_finished_call_gives_its_output_tokens_over_the_time_after_the_first_piece()
    {
        var speed = OutputSpeed.Of(Usage(output: 300, durationMs: 7000, firstTokenMs: 1000));

        Assert.Equal(new OutputSpeed(50, Live: false), speed);
    }

    [Fact]
    public void What_the_server_measured_itself_is_used_when_it_says_so()
    {
        var speed = OutputSpeed.Of(Usage(output: 300, durationMs: 7000, firstTokenMs: 1000, timings: """{"predicted_n":300,"predicted_per_second":61.5}"""));

        Assert.Equal(new OutputSpeed(61.5, Live: false), speed);
    }

    [Fact]
    public void A_call_with_no_output_or_one_that_arrived_all_at_once_gives_no_figure()
    {
        Assert.Null(OutputSpeed.Of(null));
        Assert.Null(OutputSpeed.Of(Usage(output: 0, durationMs: 7000, firstTokenMs: 1000)));
        Assert.Null(OutputSpeed.Of(Usage(output: 300, durationMs: 2000, firstTokenMs: 1990)));
    }

    [Fact]
    public void A_stream_gives_its_pieces_a_second_once_it_has_run_for_a_moment()
    {
        var stream = new StreamSpeed();
        long start = Stopwatch.GetTimestamp();
        Assert.Null(stream.At(start));

        for (int piece = 0; piece <= 20; piece++)
        {
            stream.Count(After(start, piece * 25));
        }

        Assert.Null(stream.At(After(start, 500)));
        var speed = stream.At(After(start, 2000));
        Assert.True(speed is { Live: true });
        Assert.Equal(10, speed!.Value.TokensPerSecond, precision: 3);
    }

    [Fact]
    public async Task A_session_that_is_not_streaming_gives_the_speed_of_its_last_call()
    {
        using var h = new SessionHarness();
        h.Provider.Reply(new TextChunk("hello"), new CallFinished("stop", new ProviderUsage(100, 0, 40, null, null, """{"predicted_per_second":33.3}""")));
        using var session = h.NewSession();
        Assert.Null(session.Speed);

        await session.RunAsync("go", CancellationToken.None);

        Assert.Equal(new OutputSpeed(33.3, Live: false), session.Speed);
    }

    [Theory]
    [InlineData(42.34, false, " · 42.3 tok/s")]
    [InlineData(7.0, true, " · ~7.0 tok/s")]
    public void The_status_bar_shows_one_decimal_and_marks_a_live_figure(double tokensPerSecond, bool live, string shown)
    {
        Assert.Equal(shown, ChatWindow.SpeedText(new OutputSpeed(tokensPerSecond, live)));
        Assert.Equal(string.Empty, ChatWindow.SpeedText(null));
    }

    private static long After(long start, int milliseconds) => start + (Stopwatch.Frequency * milliseconds / 1000);

    private static UsageRecord Usage(long output, long durationMs, long firstTokenMs, string? timings = null) => new()
    {
        SessionId = "s",
        Model = new ModelRef("a/m", "a", "m"),
        AgentHash = "h",
        Finish = "stop",
        OutputTokens = output,
        DurationMs = durationMs,
        TimeToFirstTokenMs = firstTokenMs,
        Timings = timings,
    };
}
