using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;

namespace KitsuneCode.Core.Providers;

/// <summary>
/// OpenAI-compatible chat completions (llama.cpp): SSE streaming, <c>reasoning_content</c>, optional
/// <c>&lt;think&gt;</c> tags, <c>chat_template_kwargs.reasoning_effort</c>, usage and llama.cpp <c>timings</c>.
/// </summary>
public sealed class OpenAIProvider(string name, ProviderConfig config, HttpClient http) : IChatProvider, ILoadedModelLookup
{
    readonly string _baseUrl = config.BaseUrl!.TrimEnd('/');

    public async IAsyncEnumerable<ProviderEvent> StreamAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/chat/completions")
        {
            Content = new StringContent(BuildBody(request).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        Authorize(message);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw ConnectionFailure(e);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode) throw await HttpFailure(response, cancellationToken);
            Stream body;
            try { body = await response.Content.ReadAsStreamAsync(cancellationToken); }
            catch (HttpRequestException e) when (!cancellationToken.IsCancellationRequested) { throw ConnectionFailure(e); }

            var events = Sse.ReadAsync(body, cancellationToken).GetAsyncEnumerator(cancellationToken);
            var splitter = request.Config.ThinkTags ? new ThinkTagSplitter() : null;
            string? finish = null;
            JsonNode? usage = null, timings = null;
            bool done = false;
            try
            {
                while (true)
                {
                    try
                    {
                        if (!await events.MoveNextAsync()) break;
                    }
                    catch (Exception e) when (e is IOException or HttpRequestException && !cancellationToken.IsCancellationRequested)
                    {
                        throw new ProviderException(ProviderErrorKind.StreamDropped, $"The stream from {name} dropped before the reply finished.", inner: e);
                    }
                    string data = events.Current.Data;
                    if (data == "[DONE]") { done = true; break; }
                    foreach (var e in ReadChunk(data, splitter, ref finish, ref usage, ref timings)) yield return e;
                }
            }
            finally
            {
                await events.DisposeAsync();
            }

            if (splitter is not null)
                foreach (var e in splitter.Flush()) yield return e;
            if (finish is null && !done)
                throw new ProviderException(ProviderErrorKind.StreamDropped, $"The stream from {name} ended before the reply finished.");
            yield return new CallFinished(NormalizeFinish(finish), ReadUsage(usage, timings));
        }
    }

    void Authorize(HttpRequestMessage message)
    {
        if (config.ApiKey is not { } key) return;
        string value;
        try { value = key.Resolve(); }
        catch (SecretException e) { throw new ProviderException(ProviderErrorKind.Config, $"Provider {name}: {e.Message}"); }
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
    }

    /// <summary>The GGUF file name of the loaded model, without <c>.gguf</c>; null when the server doesn't say.</summary>
    public async Task<string?> LoadedModelNameAsync(CancellationToken cancellationToken) => (await LoadedModelAsync(cancellationToken)).Name;

    /// <summary>
    /// What <c>GET /props</c> reports: the GGUF file name (<c>model_path</c>, without <c>.gguf</c>), whether the model
    /// takes images (<c>modalities.vision</c>), the context per slot (<c>default_generation_settings.n_ctx</c>) and the
    /// slot count (<c>total_slots</c>); null for what is missing. With <paramref name="askSlots"/> and no context in <c>/props</c>, <c>/slots</c> is asked too.
    /// Both sit beside <c>/v1</c>, under any path prefix of the base URL.
    /// </summary>
    public async Task<LoadedModelInfo> LoadedModelAsync(CancellationToken cancellationToken, bool askSlots = false)
    {
        string root = _baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? _baseUrl[..^3] : _baseUrl;
        if (await GetJsonAsync(root + "/props", cancellationToken) is not { } props) return new LoadedModelInfo(null, null);
        var path = (string?)props["model_path"];
        string file = path?[(path.LastIndexOfAny(['/', '\\']) + 1)..] ?? "";
        if (file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) file = file[..^5];
        bool? vision = props["modalities"]?["vision"] is JsonValue v && v.TryGetValue<bool>(out bool seen) ? seen : null;
        int? context = Positive(props["default_generation_settings"]?["n_ctx"]);
        int? slots = Positive(props["total_slots"]);
        if (askSlots && context is null && await GetJsonAsync(root + "/slots", cancellationToken) is JsonArray { Count: > 0 } list)
        {
            context = Positive(list[0]?["n_ctx"]);
            slots ??= list.Count;
        }
        return new LoadedModelInfo(file.Length > 0 ? file : null, vision, context, slots);
    }

    static int? Positive(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out int n) && n > 0 ? n : null;

    async Task<JsonNode?> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Get, url);
            Authorize(message);
            using var response = await http.SendAsync(message, cancellationToken);
            return response.IsSuccessStatusCode ? JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>One <c>data:</c> chunk's events. A chunk that can't be read is a retryable provider error.</summary>
    List<ProviderEvent> ReadChunk(string data, ThinkTagSplitter? splitter, ref string? finish, ref JsonNode? usage, ref JsonNode? timings)
    {
        try
        {
            var chunk = JsonNode.Parse(data)!;
            if (chunk["error"] is { } error) throw StreamError(error);
            if (chunk["usage"] is { } u && u.GetValueKind() == JsonValueKind.Object) usage = u;
            if (chunk["timings"] is { } t && t.GetValueKind() == JsonValueKind.Object) timings = t;
            if (chunk["choices"] is not JsonArray { Count: > 0 } choices) return [];
            var choice = choices[0]!;
            List<ProviderEvent> events = choice["delta"] is JsonObject delta ? [.. DeltaEvents(delta, splitter)] : [];
            if (choice["finish_reason"] is { } f && f.GetValueKind() == JsonValueKind.String) finish = (string)f!;
            return events;
        }
        catch (Exception e) when (e is not ProviderException)
        {
            throw new ProviderException(ProviderErrorKind.Server, $"{name} sent a stream chunk that can't be read ({e.Message}).", inner: e);
        }
    }

    static IEnumerable<ProviderEvent> DeltaEvents(JsonObject delta, ThinkTagSplitter? splitter)
    {
        if (delta["reasoning_content"] is { } r && r.GetValueKind() == JsonValueKind.String && ((string)r!).Length > 0)
            yield return new ReasoningChunk((string)r!);
        if (delta["content"] is { } c && c.GetValueKind() == JsonValueKind.String && ((string)c!).Length > 0)
        {
            if (splitter is null) yield return new TextChunk((string)c!);
            else foreach (var e in splitter.Feed((string)c!)) yield return e;
        }
        if (delta["tool_calls"] is JsonArray calls)
        {
            foreach (var call in calls)
            {
                int index = (int?)call!["index"] ?? 0;
                var function = call["function"];
                if (call["id"] is { } id && function?["name"] is { } fname)
                    yield return new ToolCallBegun(index, (string)id!, (string)fname!);
                if (function?["arguments"] is { } args && ((string?)args)?.Length > 0)
                    yield return new ToolCallArguments(index, (string)args!);
            }
        }
    }

    static string NormalizeFinish(string? finish) => finish switch
    {
        "tool_calls" or "function_call" => "tool_calls",
        "length" => "length",
        _ => "stop",
    };

    static ProviderUsage ReadUsage(JsonNode? usage, JsonNode? timings) => new(
        Prompt: (long?)usage?["prompt_tokens"] ?? 0,
        Cached: (long?)usage?["prompt_tokens_details"]?["cached_tokens"] ?? 0,
        Output: (long?)usage?["completion_tokens"] ?? 0,
        Reasoning: (long?)usage?["completion_tokens_details"]?["reasoning_tokens"],
        CacheWrite: null,
        Timings: timings?.ToJsonString());

    JsonObject BuildBody(ChatRequest request)
    {
        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = request.SystemPrompt } };
        int lastUser = request.Messages.Select((m, i) => (m, i)).LastOrDefault(x => x.m.Role == Role.User, (null!, -1)).Item2;
        for (int i = 0; i < request.Messages.Count; i++)
        {
            var m = request.Messages[i];
            if (m.Role == Role.User)
            {
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = UserContent(m, request.Vision) });
                continue;
            }
            var assistant = new JsonObject { ["role"] = "assistant", ["content"] = m.Text };
            bool sendReasoning = m.Model.SameModel(request.Model) && request.Config.PreserveReasoning switch
            {
                PreserveReasoning.All => true,
                PreserveReasoning.CurrentTurn => i > lastUser,
                _ => false,
            };
            string reasoning = string.Concat(m.Parts.OfType<ReasoningPart>().Select(p => p.Text));
            if (sendReasoning && reasoning.Length > 0) assistant["reasoning_content"] = reasoning;
            var calls = m.ToolCalls.ToList();
            if (calls.Count > 0)
            {
                assistant["tool_calls"] = new JsonArray([.. calls.Select(c => (JsonNode)new JsonObject
                {
                    ["id"] = c.CallId, ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = c.Tool, ["arguments"] = ArgumentsText(c) },
                })]);
            }
            messages.Add(assistant);
            foreach (var c in calls)
                messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = c.CallId, ["content"] = ToolContent(c, request.Vision) });
        }

        var body = new JsonObject
        {
            ["model"] = request.Model.Id,
            ["messages"] = messages,
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
            ["max_tokens"] = request.Config.MaxOutputTokens,
        };
        if (request.Tools.Count > 0)
        {
            body["tools"] = new JsonArray([.. request.Tools.Select(t => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = JsonNode.Parse(t.Parameters.GetRawText()),
                },
            })]);
            if (request.NoToolCalls) body["tool_choice"] = "none";
        }
        if (request.ReasoningEffort is { } effort)
            body["chat_template_kwargs"] = new JsonObject { ["reasoning_effort"] = effort };
        return body;
    }

    /// <summary>
    /// A tool result as llama.cpp takes it: plain text, or for a vision model text plus <c>image_url</c> parts with
    /// <c>data:</c> URIs (llama.cpp accepts images inside the <c>tool</c> message itself).
    /// </summary>
    static JsonNode ToolContent(ToolCallPart call, bool vision)
    {
        if (!vision || call.Images.Count == 0) return JsonValue.Create(call.Output);
        var sendable = ToolImages.For(call);
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = sendable.Text });
        foreach (var (mime, data) in sendable.Images)
            content.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{mime};base64,{data}" } });
        return content;
    }

    /// <summary>A user message: its text, and its attached images as <c>image_url</c> parts for a vision model (a placeholder line otherwise).</summary>
    static JsonNode UserContent(Message m, bool vision)
    {
        var images = m.Parts.OfType<ImagePart>().Select(p => p.Image).ToList();
        if (images.Count == 0) return JsonValue.Create(m.Text);
        if (!vision) return JsonValue.Create(m.Text + string.Concat(images.Select(i => ToolImages.NL + i.Placeholder)));
        var sendable = ToolImages.For(m.Text, images);
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = sendable.Text });
        foreach (var (mime, data) in sendable.Images)
            content.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{mime};base64,{data}" } });
        return content;
    }

    static string ArgumentsText(ToolCallPart call) =>
        call.RawInput ?? (call.Input.ValueKind == JsonValueKind.Undefined ? "{}" : call.Input.GetRawText());

    ProviderException ConnectionFailure(HttpRequestException e) =>
        e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused } || e.HttpRequestError == HttpRequestError.ConnectionError
            ? new ProviderException(ProviderErrorKind.Connection, $"No server at {_baseUrl}. Is a profile launched?", inner: e)
            : new ProviderException(ProviderErrorKind.Connection, $"Connection to {_baseUrl} failed: {e.Message}", inner: e);

    async Task<ProviderException> HttpFailure(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string body;
        try { body = await response.Content.ReadAsStringAsync(cancellationToken); }
        catch (Exception e) when (e is IOException or HttpRequestException) { body = ""; }
        int status = (int)response.StatusCode;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new ProviderException(ProviderErrorKind.Auth, $"API key rejected for provider {name}.");
        string detail = ErrorMessage(body) ?? $"HTTP {status}";
        if (status == 429)
            return new ProviderException(ProviderErrorKind.RateLimited, $"{name} is rate limiting: {detail}", RetryAfter(response));
        if (status >= 500)
            return new ProviderException(ProviderErrorKind.Server, $"{name} failed with HTTP {status}: {detail}", RetryAfter(response));
        if (IsContextOverflow(body))
            return new ProviderException(ProviderErrorKind.ContextOverflow, detail);
        return new ProviderException(ProviderErrorKind.BadRequest, detail);
    }

    ProviderException StreamError(JsonNode error)
    {
        string detail = (string?)error["message"] ?? error.ToJsonString();
        return IsContextOverflow(error.ToJsonString())
            ? new ProviderException(ProviderErrorKind.ContextOverflow, detail)
            : new ProviderException(ProviderErrorKind.Server, $"{name} reported an error mid-stream: {detail}");
    }

    static string? ErrorMessage(string body)
    {
        try { return (string?)JsonNode.Parse(body)?["error"]?["message"] ?? (body.Length > 0 ? body : null); }
        catch (JsonException) { return body.Length > 0 ? body : null; }
    }

    static bool IsContextOverflow(string body) =>
        body.Contains("exceed_context_size", StringComparison.OrdinalIgnoreCase)
        || body.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase)
        || body.Contains("exceeds the available context size", StringComparison.OrdinalIgnoreCase);

    static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var wait = response.Headers.RetryAfter is { } r ? r.Delta ?? (r.Date is { } d ? d - DateTimeOffset.UtcNow : null) : null;
        return wait is { } w && w < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }
}

/// <summary>Creates the provider adapter for a configured model.</summary>
public interface IProviderFactory
{
    IChatProvider For(string providerName);
}

public sealed class ProviderFactory(AppConfig config, HttpClient http) : IProviderFactory
{
    readonly Dictionary<string, IChatProvider> _providers = [];

    public IChatProvider For(string providerName)
    {
        lock (_providers)
        {
            if (_providers.TryGetValue(providerName, out var provider)) return provider;
            var providerConfig = config.Providers[providerName];
            provider = providerConfig.Type switch
            {
                ProviderType.Anthropic => new AnthropicProvider(providerName, providerConfig, http),
                _ => new OpenAIProvider(providerName, providerConfig, http),
            };
            _providers[providerName] = provider;
            return provider;
        }
    }

    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10) })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };
}

/// <summary>Measures a call: duration and time to the first streamed token.</summary>
public sealed class CallTimer
{
    readonly Stopwatch _watch = Stopwatch.StartNew();
    public long? FirstTokenMs { get; private set; }
    public void Token() => FirstTokenMs ??= _watch.ElapsedMilliseconds;
    public long ElapsedMs => _watch.ElapsedMilliseconds;
}
