using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Providers;

namespace KitsuneCode.Tests.Providers;

public class OpenAIProviderTests
{
    private static readonly ModelRef Local = new("local", "llama", "local");
    private static readonly ProviderConfig Llama = new() { Type = ProviderType.OpenAI, BaseUrl = "http://127.0.0.1:9931/v1" };
    private static readonly ToolDefinition Ping = new("ping", "Pings.", System.Text.Json.JsonDocument.Parse("""{"type":"object"}""").RootElement);

    [Fact]
    public async Task Replays_reasoning_and_text()
    {
        var events = await Collect(new FakeHttp().Fixture("llama/reasoning-text.sse"), Request());

        string reasoning = string.Concat(events.OfType<ReasoningChunk>().Select(e => e.Text));
        Assert.StartsWith("The user wants me to calculate 17*23", reasoning);
        Assert.Equal("391", string.Concat(events.OfType<TextChunk>().Select(e => e.Text)));
        var finished = Assert.IsType<CallFinished>(events[^1]);
        Assert.Equal("stop", finished.Finish);
        Assert.Equal(new ProviderUsage(55, 0, 62, null, null, finished.Usage.Timings), finished.Usage);
        Assert.Equal(70.69365541826306, (double)JsonNode.Parse(finished.Usage.Timings!)!["predicted_per_second"]!);
    }

    [Fact]
    public async Task Replays_a_tool_call()
    {
        var events = await Collect(new FakeHttp().Fixture("llama/tool-call.sse"), Request());

        var begun = Assert.Single(events.OfType<ToolCallBegun>());
        Assert.Equal("read", begun.Name);
        Assert.Equal("wJIdUJMF1huArKX2JzWmw59tsDdee5oD", begun.CallId);
        string args = string.Concat(events.OfType<ToolCallArguments>().Select(a => a.Fragment));
        Assert.Equal("C:/tmp/notes.txt", JsonDocument.Parse(args).RootElement.GetProperty("filePath").GetString());
        var finished = Assert.IsType<CallFinished>(events[^1]);
        Assert.Equal("tool_calls", finished.Finish);
        Assert.Equal(325, finished.Usage.Prompt);
    }

    [Fact]
    public async Task Replays_a_reply_cut_off_by_the_output_limit()
    {
        var events = await Collect(new FakeHttp().Fixture("llama/length.sse"), Request());
        var finished = Assert.IsType<CallFinished>(events[^1]);
        Assert.Equal("length", finished.Finish);
        Assert.Equal(30, finished.Usage.Cached);
    }

    [Fact]
    public async Task Sends_effort_and_limits()
    {
        var http = new FakeHttp().Fixture("llama/effort-high.sse");
        await Collect(http, Request(effort: "high"));
        var body = JsonNode.Parse(http.Bodies[0])!;
        Assert.Equal("high", (string?)body["reasoning_effort"]);
        Assert.Null(body["chat_template_kwargs"]);
        Assert.Equal(1000, (int?)body["max_tokens"]);
        Assert.True((bool?)body["stream_options"]!["include_usage"]);
        Assert.Equal("system prompt", (string?)body["messages"]![0]!["content"]);
    }

    [Fact]
    public void PreserveReasoning_currentTurn_sends_only_the_turn_in_progress()
    {
        var messages = SentMessages(PreserveReasoning.CurrentTurn);
        Assert.Equal([null, "CURRENT"], ReasoningSent(messages));
        var tool = messages.Single(m => (string?)m!["role"] == "tool")!;
        Assert.Equal("c1", (string?)tool["tool_call_id"]);
        Assert.Equal("contents", (string?)tool["content"]);
        Assert.Equal("""{"filePath":"x"}""", (string?)messages[4]!["tool_calls"]![0]!["function"]!["arguments"]);
    }

    [Fact]
    public async Task A_tool_call_whose_arguments_were_not_valid_JSON_is_sent_back_with_empty_arguments()
    {
        var call = new ToolCallPart { CallId = "c1", Tool = "read", RawInput = """{"path": "a""", Output = "The arguments for read were not valid JSON", Status = ToolStatus.Error };
        var http = new FakeHttp().Fixture("llama/reasoning-text.sse");
        await Collect(http, Request([User("go"), Assistant(string.Empty, string.Empty, null, call)]));
        var messages = JsonNode.Parse(http.Bodies[0])!["messages"]!.AsArray();
        Assert.Equal("{}", (string?)messages[2]!["tool_calls"]![0]!["function"]!["arguments"]);
    }

    [Fact]
    public async Task A_message_sent_during_a_run_goes_after_the_tool_messages()
    {
        var call = new ToolCallPart { CallId = "c1", Tool = "read", Input = JsonDocument.Parse("""{"filePath":"x"}""").RootElement, Output = "contents", Status = ToolStatus.Ok };
        var http = new FakeHttp().Fixture("llama/reasoning-text.sse");
        await Collect(http, Request([User("go"), Assistant(string.Empty, string.Empty, null, call), User("also this")]));
        var messages = JsonNode.Parse(http.Bodies[0])!["messages"]!.AsArray();
        Assert.Equal(["system", "user", "assistant", "tool", "user"], messages.Select(m => (string?)m!["role"]));
        Assert.Equal("also this", (string?)messages[4]!["content"]);
    }

    [Fact]
    public void PreserveReasoning_all_and_none()
    {
        Assert.Equal(["OLD", "CURRENT"], ReasoningSent(SentMessages(PreserveReasoning.All)));
        Assert.Equal([null, null], ReasoningSent(SentMessages(PreserveReasoning.None)));
    }

    [Fact]
    public void Reasoning_of_another_model_is_never_sent()
    {
        var other = new ModelRef("sonnet", "anthropic", "claude");
        Assert.Equal([null, "CURRENT"], ReasoningSent(SentMessages(PreserveReasoning.All, other)));
    }

    [Fact]
    public async Task Think_tags_become_reasoning()
    {
        string sse = string.Join("\n\n", new[] { "<thi", "nk>pondering", "</think>", "answer" }
            .Select(c => "data: " + new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject { ["content"] = c } }) }.ToJsonString()))
            + "\n\ndata: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
        var events = await Collect(new FakeHttp().Sse(sse), Request(thinkTags: true));
        Assert.Equal("pondering", string.Concat(events.OfType<ReasoningChunk>().Select(e => e.Text)));
        Assert.Equal("answer", string.Concat(events.OfType<TextChunk>().Select(e => e.Text)));
    }

    [Fact]
    public async Task Auth_failure_names_the_provider_not_the_key()
    {
        var error = await Assert.ThrowsAsync<ProviderException>(() =>
            Collect(new FakeHttp().Respond(HttpStatusCode.Unauthorized, """{"error":{"message":"Invalid API Key"}}"""), Request()));
        Assert.Equal(ProviderErrorKind.Auth, error.Kind);
        Assert.Equal("API key rejected for provider llama.", error.Message);
        Assert.False(error.Retryable);
    }

    [Fact]
    public async Task Bad_request_shows_the_provider_message()
    {
        var error = await Assert.ThrowsAsync<ProviderException>(() =>
            Collect(new FakeHttp().Respond(HttpStatusCode.BadRequest, """{"error":{"code":400,"message":"tools[0] is invalid"}}"""), Request()));
        Assert.Equal(ProviderErrorKind.BadRequest, error.Kind);
        Assert.Equal("tools[0] is invalid", error.Message);
    }

    [Fact]
    public async Task Context_overflow_is_recognised()
    {
        var error = await Assert.ThrowsAsync<ProviderException>(() => Collect(
            new FakeHttp().Respond(HttpStatusCode.BadRequest,
                """{"error":{"code":400,"message":"the request exceeds the available context size, try increasing it","type":"exceed_context_size_error"}}"""),
            Request()));
        Assert.Equal(ProviderErrorKind.ContextOverflow, error.Kind);
    }

    [Fact]
    public async Task Server_errors_and_refused_connections_are_retryable()
    {
        var server = await Assert.ThrowsAsync<ProviderException>(() => Collect(new FakeHttp().Respond(HttpStatusCode.ServiceUnavailable, "loading model"), Request()));
        Assert.True(server.Retryable);
        var refused = await Assert.ThrowsAsync<ProviderException>(() => Collect(
            new FakeHttp().Throw(new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException((int)SocketError.ConnectionRefused))), Request()));
        Assert.True(refused.Retryable);
        Assert.Equal("No server at http://127.0.0.1:9931/v1. Is a profile launched?", refused.Message);
    }

    [Fact]
    public async Task A_chunk_that_cannot_be_read_is_a_retryable_provider_error()
    {
        var error = await Assert.ThrowsAsync<ProviderException>(() => Collect(new FakeHttp().Sse("data: {\"choices\": [\n\n"), Request()));
        Assert.Equal(ProviderErrorKind.Server, error.Kind);
        Assert.True(error.Retryable);
        Assert.Contains("llama sent a stream event that can't be read", error.Message);
    }

    [Fact]
    public async Task A_retry_after_date_in_the_past_waits_zero()
    {
        var http = new FakeHttp().Respond(HttpStatusCode.TooManyRequests, "slow down", configure: r =>
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(-5)));
        var error = await Assert.ThrowsAsync<ProviderException>(() => Collect(http, Request()));
        Assert.Equal(ProviderErrorKind.RateLimited, error.Kind);
        Assert.Equal(TimeSpan.Zero, error.RetryAfter);
    }

    [Theory]
    [InlineData("""{"model_path":"C:\\AI\\Models\\Qwen3.8-27B-UD-Q4_K_M.gguf","model_alias":"local"}""", "Qwen3.8-27B-UD-Q4_K_M")]
    [InlineData("""{"model_path":"/models/llama-3.1-8b.GGUF"}""", "llama-3.1-8b")]
    [InlineData("""{"model_path":"plain-name"}""", "plain-name")]
    [InlineData("""{"model_alias":"local"}""", null)]
    [InlineData("""{"model_path":""}""", null)]
    public async Task The_loaded_model_is_the_gguf_file_name_from_props_at_the_server_root(string props, string? expected)
    {
        var http = new FakeHttp().Respond(HttpStatusCode.OK, props);
        var provider = new OpenAIProvider("llama", Llama, http.Client());

        Assert.Equal(expected, (await provider.LoadedModelAsync(CancellationToken.None)).Name);
        Assert.Equal("http://127.0.0.1:9931/props", http.Requests[0].RequestUri!.ToString());
    }

    [Theory]
    [InlineData("http://127.0.0.1:9931/v1", "http://127.0.0.1:9931/props")]
    [InlineData("http://host/llama/v1/", "http://host/llama/props")]
    [InlineData("http://host:8080", "http://host:8080/props")]
    public async Task The_props_url_keeps_any_path_prefix_of_the_base_url(string baseUrl, string expected)
    {
        var http = new FakeHttp().Respond(HttpStatusCode.OK, """{"model_path":"m.gguf"}""");
        var provider = new OpenAIProvider("llama", new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = baseUrl }, http.Client());

        await provider.LoadedModelAsync(CancellationToken.None);
        Assert.Equal(expected, http.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task The_props_request_carries_the_api_key_and_an_error_status_says_nothing()
    {
        using var dir = new TempDir();
        var http = new FakeHttp().Respond(HttpStatusCode.Unauthorized, "{}").Respond(HttpStatusCode.OK, """{"model_path":"m.gguf"}""");
        var keyed = new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "http://127.0.0.1:9931/v1", ApiKey = SecretRef.Parse($"{{file:{dir.File("key.txt", "test-key")}}}") };
        var provider = new OpenAIProvider("llama", keyed, http.Client());

        Assert.Null((await provider.LoadedModelAsync(CancellationToken.None)).Name);
        Assert.Equal("m", (await provider.LoadedModelAsync(CancellationToken.None)).Name);
        Assert.Equal("Bearer", http.Requests[0].Headers.Authorization!.Scheme);
    }

    [Fact]
    public async Task A_stream_that_stops_early_is_a_retryable_drop()
    {
        string partial = string.Join("\n", File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "llama", "reasoning-text.sse")).Take(20));
        var http = new FakeHttp().Sse(partial);
        var provider = new OpenAIProvider("llama", Llama, http.Client());
        var seen = new List<ProviderEvent>();
        var error = await Assert.ThrowsAsync<ProviderException>(async () =>
        {
            await foreach (var e in provider.StreamAsync(Request(), CancellationToken.None))
            {
                seen.Add(e);
            }
        });
        Assert.Equal(ProviderErrorKind.StreamDropped, error.Kind);
        Assert.NotEmpty(seen.OfType<ReasoningChunk>());
    }

    [Fact]
    public async Task A_request_that_forbids_tool_calls_keeps_the_tools_and_says_tool_choice_none()
    {
        var http = new FakeHttp().Fixture("llama/reasoning-text.sse");
        await Collect(http, Request() with { Tools = [Ping], NoToolCalls = true });
        var body = System.Text.Json.Nodes.JsonNode.Parse(http.Bodies[0])!;
        Assert.Equal("none", (string?)body["tool_choice"]);
        Assert.Equal("ping", (string?)body["tools"]![0]!["function"]!["name"]);

        var plain = new FakeHttp().Fixture("llama/reasoning-text.sse");
        await Collect(plain, Request() with { Tools = [Ping] });
        Assert.Null(System.Text.Json.Nodes.JsonNode.Parse(plain.Bodies[0])!["tool_choice"]);
    }

    [Fact]
    public async Task A_server_that_repeats_the_id_and_name_on_every_delta_still_sends_one_call()
    {
        var (begun, arguments) = await ToolCalls(
            Chunk("""{"tool_calls":[{"index":0,"id":"a","function":{"name":"read","arguments":"{\"fi"}}]}"""),
            Chunk("""{"tool_calls":[{"index":0,"id":"a","function":{"name":"read","arguments":"le\":1}"}}]}"""));

        var call = Assert.Single(begun);
        Assert.Equal(("a", "read"), (call.CallId, call.Name));
        Assert.Equal("""{"file":1}""", arguments[call.Index]);
    }

    [Fact]
    public async Task Calls_without_an_index_are_told_apart_by_their_ids()
    {
        var (begun, arguments) = await ToolCalls(
            Chunk("""{"tool_calls":[{"id":"a","function":{"name":"read","arguments":"{\"n\":1}"}}]}"""),
            Chunk("""{"tool_calls":[{"id":"b","function":{"name":"list","arguments":"{\"n\":2}"}}]}"""));

        Assert.Equal(["a", "b"], begun.Select(b => b.CallId));
        Assert.Equal(2, begun.Select(b => b.Index).Distinct().Count());
        Assert.Equal(["""{"n":1}""", """{"n":2}"""], begun.Select(b => arguments[b.Index]));
    }

    [Fact]
    public async Task A_call_with_a_name_and_no_id_is_kept_under_an_id_of_its_own()
    {
        var (begun, arguments) = await ToolCalls(
            Chunk("""{"tool_calls":[{"index":0,"function":{"name":"read","arguments":"{}"}}]}"""));

        var call = Assert.Single(begun);
        Assert.Equal("read", call.Name);
        Assert.False(string.IsNullOrEmpty(call.CallId));
        Assert.Equal("{}", arguments[call.Index]);
    }

    [Fact]
    public async Task An_empty_id_or_name_on_a_continuation_delta_does_not_start_another_call()
    {
        var (begun, arguments) = await ToolCalls(
            Chunk("""{"tool_calls":[{"id":"a","function":{"name":"read","arguments":"{\"fi"}}]}"""),
            Chunk("""{"tool_calls":[{"id":"","function":{"name":"","arguments":"le\":1"}}]}"""),
            Chunk("""{"tool_calls":[{"id":"","function":{"name":"","arguments":"}"}}]}"""));

        var call = Assert.Single(begun);
        Assert.Equal("""{"file":1}""", arguments[call.Index]);
    }

    [Fact]
    public async Task Ids_made_up_for_calls_without_one_differ_from_reply_to_reply()
    {
        var first = await ToolCalls(Chunk("""{"tool_calls":[{"index":0,"function":{"name":"read","arguments":"{}"}}]}"""));
        var second = await ToolCalls(Chunk("""{"tool_calls":[{"index":0,"function":{"name":"read","arguments":"{}"}}]}"""));

        Assert.NotEqual(first.Begun.Single().CallId, second.Begun.Single().CallId);
    }

    [Fact]
    public async Task Reasoning_is_read_from_either_field_a_server_uses()
    {
        var events = await Collect(new FakeHttp().Sse(Chunk("""{"reasoning":"thinking "}""") + Chunk("""{"reasoning_content":"on","content":"hi"}""", "stop") + "data: [DONE]\n\n"), Request());

        Assert.Equal("thinking on", string.Concat(events.OfType<ReasoningChunk>().Select(e => e.Text)));
        Assert.Equal("hi", string.Concat(events.OfType<TextChunk>().Select(e => e.Text)));
    }

    private static ChatRequest Request(
        IReadOnlyList<Message>? messages = null,
        PreserveReasoning preserve = PreserveReasoning.CurrentTurn,
        bool thinkTags = false,
        string? effort = null,
        ModelRef? model = null) =>
        new(
            model ?? Local,
            new ModelConfig { Provider = "llama", Id = "local", PreserveReasoning = preserve, ThinkTags = thinkTags, MaxOutputTokens = 1000 },
            "system prompt",
            messages ?? [User("hi")],
            [],
            effort);

    private static Message User(string text) => new() { SessionId = "s", Role = Role.User, AgentHash = "a", Model = Local, Parts = { new TextPart { Text = text } } };

    private static Message Assistant(string reasoning, string text, ModelRef? model = null, params ToolCallPart[] calls)
    {
        var m = new Message { SessionId = "s", Role = Role.Assistant, AgentHash = "a", Model = model ?? Local };
        m.Parts.Add(new ReasoningPart { Text = reasoning });
        m.Parts.Add(new TextPart { Text = text });
        m.Parts.AddRange(calls);
        return m;
    }

    private static async Task<List<ProviderEvent>> Collect(FakeHttp http, ChatRequest request)
    {
        var provider = new OpenAIProvider("llama", Llama, http.Client());
        var events = new List<ProviderEvent>();
        await foreach (var e in provider.StreamAsync(request, CancellationToken.None))
        {
            events.Add(e);
        }

        return events;
    }

    private static JsonArray SentMessages(PreserveReasoning preserve, ModelRef? earlierModel = null)
    {
        var call = new ToolCallPart { CallId = "c1", Tool = "read", Input = JsonDocument.Parse("""{"filePath":"x"}""").RootElement, Output = "contents", Status = ToolStatus.Ok };
        var history = new List<Message>
        {
            User("first"), Assistant("OLD", "first answer", earlierModel),
            User("second"), Assistant("CURRENT", string.Empty, null, call),
        };
        var http = new FakeHttp().Fixture("llama/reasoning-text.sse");
        Collect(http, Request(history, preserve)).GetAwaiter().GetResult();
        return JsonNode.Parse(http.Bodies[0])!["messages"]!.AsArray();
    }

    private static string?[] ReasoningSent(JsonArray messages) =>
        [.. messages.Where(m => (string?)m!["role"] == "assistant").Select(m => (string?)m!["reasoning_content"])];

    private static string Chunk(string delta, string? finish = null) =>
        $"data: {{\"choices\":[{{\"index\":0,\"delta\":{delta},\"finish_reason\":{(finish is null ? "null" : $"\"{finish}\"")}}}]}}\n\n";

    private static async Task<(List<ToolCallBegun> Begun, Dictionary<int, string> Arguments)> ToolCalls(params string[] chunks)
    {
        var events = await Collect(new FakeHttp().Sse(string.Concat(chunks) + "data: [DONE]\n\n"), Request());
        var arguments = new Dictionary<int, string>();
        foreach (var a in events.OfType<ToolCallArguments>())
        {
            arguments[a.Index] = arguments.GetValueOrDefault(a.Index, string.Empty) + a.Fragment;
        }

        return ([.. events.OfType<ToolCallBegun>()], arguments);
    }
}
