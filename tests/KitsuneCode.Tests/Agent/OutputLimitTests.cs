using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Providers;

namespace KitsuneCode.Tests.Agent;

public class OutputLimitTests
{
    private const string Message = "Output limit reached. Carry on directly and break the work into smaller pieces.";

    [Fact]
    public async Task Stop_is_the_default_and_keeps_todays_behaviour()
    {
        using var h = WithAgent(string.Empty);
        h.Provider.Reply(Cut(new ReasoningChunk("thinking forever")));
        using var session = h.NewSession("cutoff");
        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal("length", result.Finish);
        Assert.Single(h.Provider.Requests);
        Assert.Equal(2, session.Messages.Count);
    }

    [Fact]
    public async Task Retry_after_reasoning_only_sends_the_message_without_the_cut_off_reasoning_and_keeps_it_marked_in_the_store()
    {
        using var h = WithAgent(RetryJson());
        h.Provider.Reply(Cut(new ReasoningChunk("thinking forever"))).Text("done");
        using var session = h.NewSession("cutoff");
        var result = await session.RunAsync("go", CancellationToken.None);

        Assert.Equal("stop", result.Finish);
        var second = h.Provider.Requests[1].Messages;
        Assert.Equal(["go", Message], second.Select(m => m.Text));
        Assert.DoesNotContain(second, m => m.Parts.OfType<ReasoningPart>().Any());
        Assert.True(second[^1].Synthetic);

        var stored = h.Store.Messages(session.Id);
        var cut = stored.Single(m => m.Role == Role.Assistant && m.Finish == "length");
        Assert.Equal(MessageState.Incomplete, cut.State);
        Assert.Contains(cut.Parts, p => p is ReasoningPart { Text: "thinking forever" });
        Assert.Contains(h.Sink.Of<KitsuneCode.Core.Events.Notice>(), n => n.Message.Contains("Output limit reached"));
    }

    [Fact]
    public async Task Retry_after_a_partial_answer_keeps_the_text_and_adds_the_message()
    {
        using var h = WithAgent(RetryJson());
        h.Provider.Reply(Cut(new TextChunk("First half of the answer, "))).Text("and the rest.");
        using var session = h.NewSession("cutoff");
        await session.RunAsync("go", CancellationToken.None);

        var second = h.Provider.Requests[1].Messages;
        Assert.Equal(["go", "First half of the answer, ", Message], second.Select(m => m.Text));
        Assert.Equal([Role.User, Role.Assistant, Role.User], second.Select(m => m.Role));
    }

    [Fact]
    public async Task Retries_stop_at_maxRetries_and_a_real_user_message_resets_the_count()
    {
        using var h = WithAgent(RetryJson(maxRetries: 2));
        for (int i = 0; i < 3; i++)
        {
            h.Provider.Reply(Cut(new ReasoningChunk($"cut {i}")));
        }

        h.Provider.Reply(Cut(new ReasoningChunk("cut again"))).Text("finally");
        using var session = h.NewSession("cutoff");

        var first = await session.RunAsync("go", CancellationToken.None);
        Assert.Equal("length", first.Finish);
        Assert.Equal(3, h.Provider.Requests.Count);

        var second = await session.RunAsync("try again", CancellationToken.None);
        Assert.Equal("stop", second.Finish);
        Assert.Equal(5, h.Provider.Requests.Count);
    }

    [Fact]
    public async Task The_export_marks_the_automatic_retry()
    {
        using var h = WithAgent(RetryJson());
        h.Provider.Reply(Cut(new ReasoningChunk("thinking"))).Text("done");
        using var session = h.NewSession("cutoff");
        await session.RunAsync("go", CancellationToken.None);

        var messages = SessionExporter.Export(h.Store, session.Id)["messages"]!.AsArray();
        var info = messages.Select(m => m!["info"]!).ToList();
        Assert.Contains(info, i => i["finish"]?.GetValue<string>() == "length" && i["error"] is not null);
        var note = messages.Single(m => m!["info"]!["synthetic"]!.GetValue<bool>());
        Assert.Equal(Message, note!["parts"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void The_first_run_build_agent_retries_and_plan_stops()
    {
        using var h = new SessionHarness();
        var config = h.Services().Config;
        Assert.Equal(KitsuneCode.Core.Config.OutputLimitAction.Retry, config.Agent("build").OnOutputLimit.Action);
        Assert.Equal(Message, config.Agent("build").OnOutputLimit.Message);
        Assert.Equal(2, config.Agent("build").OnOutputLimit.MaxRetries);
        Assert.Equal(KitsuneCode.Core.Config.OutputLimitAction.Stop, config.Agent("plan").OnOutputLimit.Action);
    }

    [Fact]
    public void A_retry_without_a_message_or_with_negative_retries_is_a_config_error()
    {
        using var noMessage = WithAgent(""", "onOutputLimit": { "action": "retry", "message": " " }""");
        Assert.Contains("onOutputLimit.message", Assert.Throws<KitsuneCode.Core.Config.ConfigException>(() => noMessage.Services().Config.Agent("cutoff")).Message);
        using var negative = WithAgent(""", "onOutputLimit": { "action": "stop", "maxRetries": -1 }""");
        Assert.Contains("onOutputLimit.maxRetries", Assert.Throws<KitsuneCode.Core.Config.ConfigException>(() => negative.Services().Config.Agent("cutoff")).Message);
    }

    private static SessionHarness WithAgent(string onOutputLimit) => new(paths =>
        File.WriteAllText(Path.Combine(paths.AgentsDir, "cutoff.json"), $$"""{ "name": "cutoff", "systemPrompt": "p", "environment": false {{onOutputLimit}} }"""));

    private static ProviderEvent[] Cut(params ProviderEvent[] events) =>
        [.. events, new CallFinished("length", new ProviderUsage(100, 0, 512, null, null, null))];

    private static string RetryJson(int maxRetries = 2) => $$""", "onOutputLimit": { "action": "retry", "message": "{{Message}}", "maxRetries": {{maxRetries}} }""";
}
