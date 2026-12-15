using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Providers;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Providers;

/// <summary>
/// Replays Anthropic streams. No API key was available to record real ones, so the fixtures are written by hand in
/// the documented SSE format (message_start … message_stop, thinking/signature/input_json deltas, error events).
/// </summary>
public sealed class AnthropicProviderTests : IDisposable
{
    private const string KeyVariable = "KC_TEST_ANTHROPIC_KEY";
    private const string KeyValue = "sk-ant-test-NEVER-LOGGED-42";
    private static readonly ModelRef Opus = new("opus", "anthropic", "claude-opus-5-5");

    // The key variables these tests set are cleared when the class is done with them.
    public void Dispose()
    {
        Environment.SetEnvironmentVariable(KeyVariable, null);
    }

    [Fact]
    public async Task Usage_in_message_delta_wins_over_the_rough_count_of_message_start()
    {
        // QwenCloud's Anthropic address: input 34328 and no cache at the start, the real numbers at the end.
        var events = await Collect(new FakeHttp().Fixture("anthropic/usage-in-delta.sse"), Request());

        var usage = events.OfType<CallFinished>().Single().Usage;
        Assert.Equal(14 + 34341, usage.Prompt);
        Assert.Equal(34341, usage.Cached);
        Assert.Equal(13, usage.Output);
        Assert.Equal(0, usage.CacheWrite);
    }

    [Fact]
    public async Task Without_usage_in_message_delta_the_start_counts_stand_and_only_output_comes_from_the_end()
    {
        // The documented Anthropic stream: message_start has the input and cache numbers, message_delta only output_tokens.
        var events = await Collect(new FakeHttp().Fixture("anthropic/thinking-text.sse"), Request());

        var usage = events.OfType<CallFinished>().Single().Usage;
        Assert.Equal(20 + 3000 + 1500, usage.Prompt);
        Assert.Equal(3000, usage.Cached);
        Assert.Equal(1500, usage.CacheWrite);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(CacheLifetime.FiveMinutes, null)]
    [InlineData(CacheLifetime.OneHour, "1h")]
    public async Task Every_cache_marker_asks_for_an_hour_only_when_the_provider_is_set_to_it(CacheLifetime? lifetime, string? ttl)
    {
        Environment.SetEnvironmentVariable(KeyVariable, KeyValue);
        var config = Config();
        config.CacheLifetime = lifetime;
        var http = new FakeHttp().Fixture("anthropic/thinking-text.sse");
        var ping = new ToolDefinition("ping", "Pings.", JsonDocument.Parse("""{"type":"object"}""").RootElement);
        await foreach (var _ in new AnthropicProvider("anthropic", config, http.Client()).StreamAsync(Request([User("hi")], tools: [ping]), CancellationToken.None))
        {
        }

        var body = JsonNode.Parse(http.Bodies[0])!;
        JsonNode?[] markers = [body["tools"]![0]!["cache_control"], body["system"]![0]!["cache_control"], body["messages"]![0]!["content"]![0]!["cache_control"]];
        Assert.All(markers, marker =>
        {
            Assert.Equal("ephemeral", (string?)marker!["type"]);
            Assert.Equal(ttl, (string?)marker["ttl"]);
        });
    }

    [Fact]
    public async Task The_cache_breakpoint_never_lands_on_a_thinking_block()
    {
        var reply = new Message { SessionId = "s", Role = Role.Assistant, AgentHash = "a", Model = Opus, Finish = "stop", Parts = { new TextPart { Text = "answer" }, new ReasoningPart { Text = "hm", Signature = "sig" } } };
        var http = new FakeHttp().Fixture("anthropic/thinking-text.sse");
        await Collect(http, Request([User("hi"), reply]));
        var content = JsonNode.Parse(http.Bodies[0])!["messages"]![1]!["content"]!.AsArray();
        Assert.Equal(["text", "thinking"], content.Select(b => (string)b!["type"]!));
        Assert.NotNull(content[0]!["cache_control"]);
        Assert.Null(content[1]!["cache_control"]);
    }

    [Fact]
    public async Task Replays_thinking_with_a_signature_and_cache_usage()
    {
        var http = new FakeHttp().Fixture("anthropic/thinking-text.sse");
        var events = await Collect(http, Request());

        Assert.Equal("17*23 is 17*20 plus 51.", string.Concat(events.OfType<ReasoningChunk>().Select(e => e.Text)));
        Assert.Equal("EqQBCgIYAhIM1gbcDa9GJwZA2b3hGgxBdjrkzLoky3dl1pkiMOYds", Assert.Single(events.OfType<ReasoningSigned>()).Signature);
        Assert.Equal("391", string.Concat(events.OfType<TextChunk>().Select(e => e.Text)));
        var finished = Assert.IsType<CallFinished>(events[^1]);
        Assert.Equal("stop", finished.Finish);
        Assert.Equal(new ProviderUsage(4520, 3000, 42, null, 1500, null), finished.Usage);

        var request = http.Requests[0];
        Assert.Equal(KeyValue, request.Headers.GetValues("x-api-key").Single());
        Assert.Equal(AnthropicProvider.ApiVersion, request.Headers.GetValues("anthropic-version").Single());
        Assert.EndsWith("/v1/messages", request.RequestUri!.AbsoluteUri);
        Assert.DoesNotContain(KeyValue, http.Bodies[0]);
    }

    [Fact]
    public async Task Replays_a_tool_call()
    {
        var events = await Collect(new FakeHttp().Fixture("anthropic/tool-use.sse"), Request());
        var begun = Assert.Single(events.OfType<ToolCallBegun>());
        Assert.Equal(("toolu_01AbC", "read", 2), (begun.CallId, begun.Name, begun.Index));
        var args = string.Concat(events.OfType<ToolCallArguments>().Select(a => a.Fragment));
        Assert.Equal("C:/tmp/notes.txt", JsonDocument.Parse(args).RootElement.GetProperty("filePath").GetString());
        Assert.Equal("sig-omitted-display", Assert.Single(events.OfType<ReasoningSigned>()).Signature);
        Assert.Equal("tool_calls", Assert.IsType<CallFinished>(events[^1]).Finish);
    }

    [Fact]
    public async Task Replays_redacted_thinking_and_a_reply_cut_off_by_max_tokens()
    {
        var events = await Collect(new FakeHttp().Fixture("anthropic/redacted-max-tokens.sse"), Request());
        Assert.StartsWith("EmwKAhgBEgy3", Assert.Single(events.OfType<ReasoningRedacted>()).Data);
        Assert.Equal("length", Assert.IsType<CallFinished>(events[^1]).Finish);
    }

    [Fact]
    public async Task An_overloaded_error_mid_stream_is_retryable()
    {
        var error = await Assert.ThrowsAsync<ProviderException>(() => Collect(new FakeHttp().Fixture("anthropic/overloaded-mid-stream.sse"), Request()));
        Assert.True(error.Retryable);
        Assert.Contains("overloaded", error.Message);
    }

    [Fact]
    public async Task A_refused_connection_an_event_that_cannot_be_read_and_a_stream_that_ends_early_are_retryable()
    {
        var refused = await Assert.ThrowsAsync<ProviderException>(() => Collect(
            new FakeHttp().Throw(new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException((int)SocketError.ConnectionRefused))), Request()));
        Assert.Equal(ProviderErrorKind.Connection, refused.Kind);
        Assert.StartsWith("No server at ", refused.Message);
        Assert.EndsWith("/v1.", refused.Message);

        var unreadable = await Assert.ThrowsAsync<ProviderException>(() => Collect(new FakeHttp().Sse("data: {\"type\": \n\n"), Request()));
        Assert.Equal(ProviderErrorKind.Server, unreadable.Kind);
        Assert.Contains("anthropic sent a stream event that can't be read", unreadable.Message);

        var early = await Assert.ThrowsAsync<ProviderException>(() => Collect(new FakeHttp().Sse("data: {\"type\": \"message_start\", \"message\": {}}\n\n"), Request()));
        Assert.Equal(ProviderErrorKind.StreamDropped, early.Kind);
        Assert.True(early.Retryable);
    }

    [Fact]
    public async Task An_error_mid_stream_of_a_kind_it_does_not_know_is_not_tried_again()
    {
        var error = await Assert.ThrowsAsync<ProviderException>(() => Collect(
            new FakeHttp().Sse("data: {\"type\": \"error\", \"error\": {\"type\": \"invalid_request_error\", \"message\": \"no such thing\"}}\n\n"), Request()));

        Assert.Equal(ProviderErrorKind.BadRequest, error.Kind);
        Assert.False(error.Retryable);
        Assert.Equal("no such thing", error.Message);
    }

    [Fact]
    public async Task Rate_limits_and_529_carry_retry_after()
    {
        var http = new FakeHttp().Respond((HttpStatusCode)429, """{"type":"error","error":{"type":"rate_limit_error","message":"slow down"}}""");
        var handler = new RetryAfterHandler(http, TimeSpan.FromSeconds(7));
        Environment.SetEnvironmentVariable(KeyVariable, KeyValue);
        var provider = new AnthropicProvider("anthropic", Config(), new HttpClient(handler));
        var limited = await Assert.ThrowsAsync<ProviderException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(Request(), CancellationToken.None))
            {
            }
        });
        Assert.Equal((ProviderErrorKind.RateLimited, TimeSpan.FromSeconds(7)), (limited.Kind, limited.RetryAfter));

        var overloaded = await Assert.ThrowsAsync<ProviderException>(() => Collect(new FakeHttp().Respond((HttpStatusCode)529, """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"""), Request()));
        Assert.True(overloaded.Retryable);
        var auth = await Assert.ThrowsAsync<ProviderException>(() => Collect(new FakeHttp().Respond(HttpStatusCode.Unauthorized, """{"error":{"message":"invalid x-api-key"}}"""), Request()));
        Assert.Equal("API key rejected for provider anthropic.", auth.Message);
        var tooLong = await Assert.ThrowsAsync<ProviderException>(() => Collect(new FakeHttp().Respond(HttpStatusCode.BadRequest, """{"error":{"type":"invalid_request_error","message":"prompt is too long: 1200000 tokens > 1000000 maximum"}}"""), Request()));
        Assert.Equal(ProviderErrorKind.ContextOverflow, tooLong.Kind);
    }

    [Fact]
    public async Task A_message_sent_during_a_run_joins_the_tool_results_in_one_user_message_after_them()
    {
        var call = new ToolCallPart { CallId = "toolu_1", Tool = "read", Input = JsonDocument.Parse("""{"filePath":"x"}""").RootElement, Output = "file text", Status = ToolStatus.Ok };
        var history = new List<Message>
        {
            User("go"),
            new() { SessionId = "s", Role = Role.Assistant, AgentHash = "a", Model = Opus, Parts = { call } },
            User("also this"),
        };
        var http = new FakeHttp().Fixture("anthropic/thinking-text.sse");
        await Collect(http, Request(history));
        var messages = JsonNode.Parse(http.Bodies[0])!["messages"]!.AsArray();
        Assert.Equal(["user", "assistant", "user"], messages.Select(m => (string?)m!["role"]));
        var last = messages[2]!["content"]!.AsArray();
        Assert.Equal(["tool_result", "text"], last.Select(b => (string?)b!["type"]));
        Assert.Equal("also this", (string?)last[1]!["text"]);
    }

    [Fact]
    public async Task History_sends_signed_thinking_drops_unsigned_reasoning_and_sends_tool_results_as_user_blocks()
    {
        var other = new ModelRef("local", "llama", "local");
        var call = new ToolCallPart { CallId = "toolu_1", Tool = "read", Input = JsonDocument.Parse("""{"filePath":"x"}""").RootElement, Output = "file text", Status = ToolStatus.Ok };
        var failed = new ToolCallPart { CallId = "toolu_2", Tool = "bash", Input = JsonDocument.Parse("""{"command":"x"}""").RootElement, Output = "boom", Status = ToolStatus.Error };
        var history = new List<Message>
        {
            User("first"),
            new() { SessionId = "s", Role = Role.Assistant, AgentHash = "a", Model = other, Parts = { new ReasoningPart { Text = "llama thoughts" }, new TextPart { Text = "from llama" } } },
            User("second"),
            new()
            {
                SessionId = "s", Role = Role.Assistant, AgentHash = "a", Model = Opus,
                Parts = { new ReasoningPart { Text = "mine", Signature = "SIG" }, new ReasoningPart { Redacted = "RED" }, call, failed },
            },
            User("third"),
        };
        var tools = new List<ToolDefinition> { new("read", "Reads.", JsonDocument.Parse("""{"type":"object"}""").RootElement), new("bash", "Runs.", JsonDocument.Parse("""{"type":"object"}""").RootElement) };
        var http = new FakeHttp().Fixture("anthropic/thinking-text.sse");
        await Collect(http, Request(history, tools: tools));
        var body = JsonNode.Parse(http.Bodies[0])!;
        var messages = body["messages"]!.AsArray();

        Assert.Equal(["user", "assistant", "user", "assistant", "user"], messages.Select(m => (string?)m!["role"]));
        Assert.Equal(["text"], messages[1]!["content"]!.AsArray().Select(b => (string?)b!["type"]));
        var mine = messages[3]!["content"]!.AsArray();
        Assert.Equal(["thinking", "redacted_thinking", "tool_use", "tool_use"], mine.Select(b => (string?)b!["type"]));
        Assert.Equal(("mine", "SIG"), ((string?)mine[0]!["thinking"], (string?)mine[0]!["signature"]));
        var results = messages[4]!["content"]!.AsArray();
        Assert.Equal(["tool_result", "tool_result", "text"], results.Select(b => (string?)b!["type"]));
        Assert.Equal((false, true), ((bool)results[0]!["is_error"]!, (bool)results[1]!["is_error"]!));
        Assert.Equal("third", (string?)results[2]!["text"]);

        // Cache breakpoints: the last tool, the system prompt and the last message block.
        Assert.NotNull(body["tools"]![1]!["cache_control"]);
        Assert.Null(body["tools"]![0]!["cache_control"]);
        Assert.NotNull(body["system"]![0]!["cache_control"]);
        Assert.NotNull(results[2]!["cache_control"]);
    }

    [Fact]
    public async Task Whitespace_only_text_blocks_are_not_sent()
    {
        var history = new List<Message>
        {
            User("first"),
            new() { SessionId = "s", Role = Role.Assistant, AgentHash = "a", Model = Opus, Parts = { new ReasoningPart { Text = "t", Signature = "SIG" }, new TextPart { Text = "\n\n  " } } },
            User(" "),
        };
        var http = new FakeHttp().Fixture("anthropic/thinking-text.sse");
        await Collect(http, Request(history));
        var messages = JsonNode.Parse(http.Bodies[0])!["messages"]!.AsArray();
        Assert.Equal(["thinking"], messages[1]!["content"]!.AsArray().Select(b => (string?)b!["type"]));
        Assert.Equal("(empty)", (string?)messages[2]!["content"]![0]!["text"]);
    }

    [Fact]
    public async Task A_signature_after_redacted_thinking_opens_no_new_block_on_the_redacted_one()
    {
        using var h = new SessionHarness();
        h.Provider.Reply(new ReasoningRedacted("RED"), new ReasoningSigned("SIG"), new TextChunk("a"), new CallFinished("stop", new ProviderUsage(1, 0, 1, null, null, null)));
        using var session = h.NewSession();
        await session.RunAsync("q", CancellationToken.None);
        var reasoning = h.Store.Messages(session.Id)[^1].Parts.OfType<ReasoningPart>().ToList();
        Assert.Equal(("RED", null), (reasoning[0].Redacted, reasoning[0].Signature));
    }

    [Fact]
    public async Task Effort_is_adaptive_thinking_or_a_budget_for_older_models()
    {
        var http = new FakeHttp().Fixture("anthropic/thinking-text.sse").Fixture("anthropic/thinking-text.sse").Fixture("anthropic/thinking-text.sse");
        await Collect(http, Request(model: Model(new ReasoningLevels(["low", "medium", "high", "xhigh", "max"])), effort: "xhigh"));
        await Collect(http, Request(model: Model(new ReasoningLevels(new Dictionary<string, int> { ["low"] = 2048, ["high"] = 16000 })), effort: "high"));
        await Collect(http, Request());

        var adaptive = JsonNode.Parse(http.Bodies[0])!;
        Assert.Equal(("adaptive", "summarized", "xhigh"), ((string?)adaptive["thinking"]!["type"], (string?)adaptive["thinking"]!["display"], (string?)adaptive["output_config"]!["effort"]));
        var budget = JsonNode.Parse(http.Bodies[1])!;
        Assert.Equal(("enabled", 16000), ((string?)budget["thinking"]!["type"], (int)budget["thinking"]!["budget_tokens"]!));
        Assert.Null(budget["output_config"]);
        var plain = JsonNode.Parse(http.Bodies[2])!;
        Assert.Null(plain["thinking"]);
        Assert.Equal(64000, (int)plain["max_tokens"]!);
        Assert.Null(plain["temperature"]);
    }

    [Fact]
    public async Task Adaptive_thinking_asks_for_thinking_from_before_a_tool_change_to_be_dropped()
    {
        var http = new FakeHttp().Fixture("anthropic/thinking-text.sse").Fixture("anthropic/thinking-text.sse").Fixture("anthropic/thinking-text.sse");
        await Collect(http, Request(model: Model(new ReasoningLevels(["low", "high"])), effort: "high"));
        await Collect(http, Request(model: Model(new ReasoningLevels(new Dictionary<string, int> { ["high"] = 16000 })), effort: "high"));
        await Collect(http, Request());

        var adaptive = JsonNode.Parse(http.Bodies[0])!;
        Assert.Equal("drop_block", (string?)adaptive["thinking"]!["block_binding"]!["prefix_mismatch_behavior"]);
        Assert.Equal(AnthropicProvider.ThinkingBindingBeta, http.Requests[0].Headers.GetValues("anthropic-beta").Single());

        Assert.Null(JsonNode.Parse(http.Bodies[1])!["thinking"]!["block_binding"]);
        Assert.False(http.Requests[1].Headers.Contains("anthropic-beta"));
        Assert.False(http.Requests[2].Headers.Contains("anthropic-beta"));
    }

    [Fact]
    public async Task A_session_on_anthropic_keeps_the_key_out_of_events_the_database_and_the_export()
    {
        Environment.SetEnvironmentVariable(KeyVariable, KeyValue);
        using var h = new SessionHarness(paths =>
        {
            SessionHarness.AddProviderFile(paths, "anthropic", $$"""
                {
                  "connection": { "type": "anthropic", "apiKey": "{env:{{KeyVariable}}}" },
                  "models": { "opus": { "id": "claude-opus-5-5", "reasoningLevels": ["low", "high"], "reasoningEffort": "low" } }
                }
                """);
            File.WriteAllText(paths.ConfigFile, File.ReadAllText(paths.ConfigFile).Replace("\"model\": \"llama/local\"", "\"model\": \"anthropic/opus\""));
        });
        var http = new FakeHttp().Fixture("anthropic/tool-use.sse").Fixture("anthropic/thinking-text.sse");
        var services = h.Services();
        var anthropic = new ProviderFactory(services.Config.App, http.Client());
        var sink = new RecordingSink();
        using var session = AgentSession.Create(new SessionServices { Config = services.Config, Store = services.Store, Providers = anthropic, Tools = services.Tools }, sink, h.Folder, null, null);
        var result = await session.RunAsync("read notes", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        var second = JsonNode.Parse(http.Bodies[1])!["messages"]!.AsArray();
        Assert.Equal("sig-omitted-display", (string?)second[1]!["content"]![0]!["signature"]);
        string everything = string.Join("\n", sink.Events.Select(e => e.ToString()))
            + SessionExporter.Export(h.Store, session.Id).ToJsonString()
            + string.Join("\n", Directory.EnumerateFiles(h.Dir, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".sh")).Select(f =>
            {
                try
                {
                    return File.ReadAllText(f);
                }
catch (IOException)
{
    return string.Empty;
}
}));
        Assert.DoesNotContain(KeyValue, everything);
    }

    [Fact]
    public async Task A_request_that_forbids_tool_calls_keeps_the_tools_and_says_tool_choice_none()
    {
        var ping = new ToolDefinition("ping", "Pings.", System.Text.Json.JsonDocument.Parse("""{"type":"object"}""").RootElement);
        var http = new FakeHttp().Fixture("anthropic/thinking-text.sse");
        await Collect(http, Request(tools: [ping]) with { NoToolCalls = true });
        var body = System.Text.Json.Nodes.JsonNode.Parse(http.Bodies[0])!;
        Assert.Equal("none", (string?)body["tool_choice"]!["type"]);
        Assert.Equal("ping", (string?)body["tools"]![0]!["name"]);

        var plain = new FakeHttp().Fixture("anthropic/thinking-text.sse");
        await Collect(plain, Request(tools: [ping]));
        Assert.Null(System.Text.Json.Nodes.JsonNode.Parse(plain.Bodies[0])!["tool_choice"]);
    }

    [Fact]
    public async Task A_window_that_ran_out_ends_the_reply_as_length_and_a_refusal_is_an_error_not_a_plain_stop()
    {
        Environment.SetEnvironmentVariable(KeyVariable, KeyValue);
        var events = await Collect(new FakeHttp().Sse(StopStream("model_context_window_exceeded")), Request());
        Assert.Equal("length", Assert.IsType<CallFinished>(events[^1]).Finish);

        var refused = await Assert.ThrowsAsync<ProviderException>(() => Collect(new FakeHttp().Sse(StopStream("refusal")), Request()));
        Assert.Equal(ProviderErrorKind.BadRequest, refused.Kind);
        Assert.Contains("refusal", refused.Message);
    }

    [Fact]
    public async Task The_error_that_input_and_max_tokens_exceed_the_context_limit_is_an_overflow()
    {
        Environment.SetEnvironmentVariable(KeyVariable, KeyValue);
        var error = await Assert.ThrowsAsync<ProviderException>(() => Collect(
            new FakeHttp().Respond(HttpStatusCode.BadRequest,
                """{"error":{"type":"invalid_request_error","message":"input length and `max_tokens` exceed context limit: 190000 + 32000 > 200000"}}"""),
            Request()));
        Assert.Equal(ProviderErrorKind.ContextOverflow, error.Kind);
    }

    private static ProviderConfig Config() => new() { Type = ProviderType.Anthropic, ApiKey = SecretRef.Parse($"{{env:{KeyVariable}}}") };

    private static ModelConfig Model(ReasoningLevels? levels = null) =>
        new() { Provider = "anthropic", Id = "claude-opus-5-5", MaxOutputTokens = 64000, ReasoningLevels = levels };

    private static ChatRequest Request(IReadOnlyList<Message>? messages = null, ModelConfig? model = null, string? effort = null, IReadOnlyList<ToolDefinition>? tools = null) =>
        new(Opus, model ?? Model(), "system prompt", messages ?? [User("hi")], tools ?? [], effort);

    private static Message User(string text) => new() { SessionId = "s", Role = Role.User, AgentHash = "a", Model = Opus, Parts = { new TextPart { Text = text } } };

    private static async Task<List<ProviderEvent>> Collect(FakeHttp http, ChatRequest request)
    {
        Environment.SetEnvironmentVariable(KeyVariable, KeyValue);
        var events = new List<ProviderEvent>();
        await foreach (var e in new AnthropicProvider("anthropic", Config(), http.Client()).StreamAsync(request, CancellationToken.None))
        {
            events.Add(e);
        }

        return events;
    }

    private static string StopStream(string stopReason) => """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_01","type":"message","role":"assistant","model":"m","content":[],"stop_reason":null,"usage":{"input_tokens":10,"output_tokens":0}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"partial"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"STOP"},"usage":{"output_tokens":5}}

        event: message_stop
        data: {"type":"message_stop"}


        """.Replace("STOP", stopReason);

    private sealed class RetryAfterHandler(HttpMessageHandler inner, TimeSpan delay) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(delay);
            return response;
        }
    }
}
