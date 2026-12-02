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
/// <c>&lt;think&gt;</c> tags, <c>reasoning_effort</c>, usage and llama.cpp <c>timings</c>.
/// </summary>
public sealed class OpenAIProvider(string name, ProviderConfig config, HttpClient http) : IChatProvider, ILoadedModelLookup
{
    private readonly string _baseUrl = config.Address!.TrimEnd('/');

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
            response = await ProviderHttp.SendStreamingAsync(http, message, cancellationToken);
        }
        catch (Exception e) when (ProviderHttp.IsConnectionFailure(e, cancellationToken))
        {
            throw ConnectionFailure(e);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw await HttpFailure(response, cancellationToken);
            }

            Stream body;
            try
            {
                body = await response.Content.ReadAsStreamAsync(cancellationToken);
            }
            catch (Exception e) when (ProviderHttp.IsConnectionFailure(e, cancellationToken))
            {
                throw ConnectionFailure(e);
            }

            var events = Sse.ReadAsync(body, cancellationToken).GetAsyncEnumerator(cancellationToken);
            var splitter = request.Config.ThinkTags ? new ThinkTagSplitter() : null;
            var toolCalls = new ToolCallTracker();
            string? finish = null;
            JsonNode? usage = null, timings = null;
            bool done = false;
            try
            {
                while (true)
                {
                    try
                    {
                        if (!await events.MoveNextAsync())
                        {
                            break;
                        }
                    }
                    catch (Exception e) when (e is IOException or HttpRequestException && !cancellationToken.IsCancellationRequested)
                    {
                        throw new ProviderException(ProviderErrorKind.StreamDropped, $"The stream from {name} dropped before the reply finished.", inner: e);
                    }
                    string data = events.Current.Data;
                    if (data == "[DONE]")
                    {
                        done = true;
                        break;
                    }
                    foreach (var e in ReadChunk(data, splitter, toolCalls, ref finish, ref usage, ref timings))
                    {
                        yield return e;
                    }
                }
            }
            finally
            {
                await events.DisposeAsync();
            }

            if (splitter is not null)
            {
                foreach (var e in splitter.Flush())
                {
                    yield return e;
                }
            }

            if (finish is null && !done)
            {
                throw new ProviderException(ProviderErrorKind.StreamDropped, $"The stream from {name} ended before the reply finished.");
            }

            yield return new CallFinished(NormalizeFinish(finish), ReadUsage(usage, timings));
        }
    }

    /// <summary>
    /// What <c>GET /props</c> reports: the GGUF file name (<c>model_path</c>, without <c>.gguf</c>), whether the model
    /// takes images (<c>modalities.vision</c>), the context per slot (<c>default_generation_settings.n_ctx</c>), the
    /// slot count (<c>total_slots</c>), the output limit (<c>n_predict</c>, none when it is not above 0) and the reasoning format of the
    /// generation settings; null for what is missing. With <paramref name="askSlots"/> and no context in <c>/props</c>, <c>/slots</c> is asked too.
    /// Both sit beside <c>/v1</c>, under any path prefix of the base URL.
    /// </summary>
    public async Task<LoadedModelInfo> LoadedModelAsync(CancellationToken cancellationToken, bool askSlots = false)
    {
        string root = _baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? _baseUrl[..^3] : _baseUrl;
        if (await GetJsonAsync(root + "/props", cancellationToken) is not { } props)
        {
            return new LoadedModelInfo(null, null);
        }

        var path = (string?)props["model_path"];
        string file = path?[(path.LastIndexOfAny(['/', '\\']) + 1)..] ?? string.Empty;
        if (file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
        {
            file = file[..^5];
        }

        bool? vision = props["modalities"]?["vision"] is JsonValue v && v.TryGetValue<bool>(out bool seen) ? seen : null;
        int? context = Positive(props["default_generation_settings"]?["n_ctx"]);
        int? slots = Positive(props["total_slots"]);
        if (askSlots && context is null && await GetJsonAsync(root + "/slots", cancellationToken) is JsonArray { Count: > 0 } list)
        {
            context = Positive(list[0]?["n_ctx"]);
            slots ??= list.Count;
        }
        var settings = props["default_generation_settings"];
        int? outputLimit = Positive(settings?["params"]?["n_predict"] ?? settings?["n_predict"]);
        string? reasoningFormat = (settings?["params"]?["reasoning_format"] ?? settings?["reasoning_format"]) is JsonValue format && format.TryGetValue<string>(out var named) ? named : null;
        return new LoadedModelInfo(file.Length > 0 ? file : null, vision, context, slots, ReasoningLevelsOf(props), outputLimit, reasoningFormat);
    }

    public async Task<string?> FirstListedModelAsync(CancellationToken cancellationToken) =>
        await GetJsonAsync(_baseUrl + "/models", cancellationToken) is { } list && list["data"] is JsonArray { Count: > 0 } data && data[0]?["id"] is JsonValue id && id.TryGetValue<string>(out var first) && first.Length > 0 ? first : null;

    /// <summary>The levels the loaded model's chat template takes, lowest to highest (<c>chat_template_caps.reasoning_effort_levels</c>); null when the server does not say, as older ones do not.</summary>
    private static IReadOnlyList<string>? ReasoningLevelsOf(JsonNode props) =>
        props["chat_template_caps"]?["reasoning_effort_levels"] is JsonArray array && array.Select(l => l is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null).OfType<string>().ToList() is { Count: > 0 } levels ? levels : null;

    private static int? Positive(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out int n) && n > 0 ? n : null;

    private static IEnumerable<ProviderEvent> DeltaEvents(JsonObject delta, ThinkTagSplitter? splitter, ToolCallTracker toolCalls)
    {
        // llama.cpp sends reasoning_content; other servers that speak the same protocol send reasoning.
        if ((delta["reasoning_content"] ?? delta["reasoning"]) is { } r && r.GetValueKind() == JsonValueKind.String && ((string)r!).Length > 0)
        {
            yield return new ReasoningChunk((string)r!);
        }

        if (delta["content"] is { } c && c.GetValueKind() == JsonValueKind.String && ((string)c!).Length > 0)
        {
            if (splitter is null)
            {
                yield return new TextChunk((string)c!);
            }
            else
            {
                foreach (var e in splitter.Feed((string)c!))
                {
                    yield return e;
                }
            }
        }
        if (delta["tool_calls"] is JsonArray calls)
        {
            foreach (var call in calls)
            {
                var function = call!["function"];
                string? id = call["id"] is { } i && i.GetValueKind() == JsonValueKind.String ? NonEmpty((string)i!) : null;
                string? functionName = function?["name"] is { } n && n.GetValueKind() == JsonValueKind.String ? NonEmpty((string)n!) : null;
                int? sourceIndex = call["index"] is { } x && x.GetValueKind() == JsonValueKind.Number ? (int)x! : null;
                int slot = toolCalls.Slot(sourceIndex, id, functionName, out var begun);
                if (begun is { } started)
                {
                    yield return new ToolCallBegun(slot, started.Id, started.Name);
                }

                if (function?["arguments"] is { } args && args.GetValueKind() == JsonValueKind.String && ((string)args!).Length > 0)
                {
                    yield return new ToolCallArguments(slot, (string)args!);
                }
            }
        }
    }

    /// <summary>
    /// Keeps the calls of one stream apart. Servers differ in how they send them: an <c>index</c> per call, or none; the id and name once, or
    /// on every delta; a name without an id. Each call gets a slot of its own, and a delta that only continues a call goes to it.
    /// </summary>
    /// <summary>Some servers send <c>""</c> for an id or name on the deltas that only continue a call.</summary>
    private static string? NonEmpty(string text) => text.Length == 0 ? null : text;

    private static string NormalizeFinish(string? finish) => finish switch
    {
        "tool_calls" or "function_call" => "tool_calls",
        "length" => "length",
        _ => "stop",
    };

    private static ProviderUsage ReadUsage(JsonNode? usage, JsonNode? timings) => new(
        Prompt: (long?)usage?["prompt_tokens"] ?? 0,
        Cached: (long?)usage?["prompt_tokens_details"]?["cached_tokens"] ?? 0,
        Output: (long?)usage?["completion_tokens"] ?? 0,
        Reasoning: (long?)usage?["completion_tokens_details"]?["reasoning_tokens"],
        CacheWrite: null,
        Timings: timings?.ToJsonString());

    /// <summary>
    /// A tool result as llama.cpp takes it: plain text, or for a vision model text plus <c>image_url</c> parts with
    /// <c>data:</c> URIs (llama.cpp accepts images inside the <c>tool</c> message itself).
    /// </summary>
    private static JsonNode ToolContent(ToolCallPart call, bool vision)
    {
        if (!vision || call.Images.Count == 0)
        {
            return JsonValue.Create(call.Output);
        }

        var sendable = ToolImages.For(call);
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = sendable.Text });
        foreach (var (mime, data) in sendable.Images)
            content.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{mime};base64,{data}" } });
        return content;
    }

    /// <summary>A user message: its text, and its attached images as <c>image_url</c> parts for a vision model (a placeholder line otherwise).</summary>
    private static JsonNode UserContent(Message m, bool vision)
    {
        var images = m.Parts.OfType<ImagePart>().Select(p => p.Image).ToList();
        if (images.Count == 0)
        {
            return JsonValue.Create(m.Text);
        }

        if (!vision)
        {
            return JsonValue.Create(m.Text + string.Concat(images.Select(i => ToolImages.NL + i.Placeholder)));
        }

        var sendable = ToolImages.For(m.Text, images);
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = sendable.Text });
        foreach (var (mime, data) in sendable.Images)
            content.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{mime};base64,{data}" } });
        return content;
    }

    // Arguments that were not valid JSON are not sent back: the server parses them, and one that can't makes every later request fail. The error result already carries the text.
    private static string ArgumentsText(ToolCallPart call) =>
        call.RawInput is null && call.Input.ValueKind != JsonValueKind.Undefined ? call.Input.GetRawText() : "{}";

    private static bool IsContextOverflow(string body) =>
        body.Contains("exceed_context_size", StringComparison.OrdinalIgnoreCase)
        || body.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase)
        || body.Contains("exceeds the available context size", StringComparison.OrdinalIgnoreCase);

    private void Authorize(HttpRequestMessage message)
    {
        if (config.ApiKey is not { } key)
        {
            return;
        }

        string value;
        try
        {
            value = key.Resolve();
        }
        catch (SecretException e)
        {
            throw new ProviderException(ProviderErrorKind.Config, $"Provider {name}: {e.Message}");
        }
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
    }

    private async Task<JsonNode?> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Get, url);
            Authorize(message);
            using var response = await http.SendAsync(message, cancellationToken);
            return response.IsSuccessStatusCode ? JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>One <c>data:</c> chunk's events. A chunk that can't be read is a retryable provider error.</summary>
    private List<ProviderEvent> ReadChunk(string data, ThinkTagSplitter? splitter, ToolCallTracker toolCalls, ref string? finish, ref JsonNode? usage, ref JsonNode? timings)
    {
        try
        {
            var chunk = JsonNode.Parse(data)!;
            if (chunk["error"] is { } error)
            {
                throw StreamError(error);
            }

            if (chunk["usage"] is { } u && u.GetValueKind() == JsonValueKind.Object)
            {
                usage = u;
            }

            if (chunk["timings"] is { } t && t.GetValueKind() == JsonValueKind.Object)
            {
                timings = t;
            }

            if (chunk["choices"] is not JsonArray { Count: > 0 } choices)
            {
                return [];
            }

            var choice = choices[0]!;
            List<ProviderEvent> events = choice["delta"] is JsonObject delta ? [.. DeltaEvents(delta, splitter, toolCalls)] : [];
            if (choice["finish_reason"] is { } f && f.GetValueKind() == JsonValueKind.String)
            {
                finish = (string)f!;
            }

            return events;
        }
        catch (Exception e) when (e is not ProviderException)
        {
            throw new ProviderException(ProviderErrorKind.Server, $"{name} sent a stream chunk that can't be read ({e.Message}).", inner: e);
        }
    }

    private JsonObject BuildBody(ChatRequest request)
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
            if (sendReasoning && reasoning.Length > 0)
            {
                assistant["reasoning_content"] = reasoning;
            }

            var calls = m.ToolCalls.ToList();
            if (calls.Count > 0)
            {
                assistant["tool_calls"] = new JsonArray([
                    .. calls.Select(c => (JsonNode)new JsonObject
                {
                    ["id"] = c.CallId, ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = c.Tool, ["arguments"] = ArgumentsText(c) },
                })
                ]);
            }
            messages.Add(assistant);
            foreach (var c in calls)
            {
                messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = c.CallId, ["content"] = ToolContent(c, request.Vision) });
            }
        }

        var body = new JsonObject
        {
            ["model"] = request.Model.Id,
            ["messages"] = messages,
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
        };
        if (!request.Config.NoOutputLimit)
        {
            body["max_tokens"] = request.Config.MaxOutputTokens;
        }

        if (request.Tools.Count > 0)
        {
            body["tools"] = new JsonArray([
                .. request.Tools.Select(t => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = JsonNode.Parse(t.Parameters.GetRawText()),
                },
            })
            ]);
            if (request.NoToolCalls)
            {
                body["tool_choice"] = "none";
            }
        }
        if (request.ReasoningEffort is { } effort)
        {
            body["reasoning_effort"] = effort;
        }

        return body;
    }

    private ProviderException ConnectionFailure(Exception e) =>
        e is TaskCanceledException ? new ProviderException(ProviderErrorKind.Connection, $"Connection to {_baseUrl} timed out.", inner: e) : e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused } || (e as HttpRequestException)?.HttpRequestError == HttpRequestError.ConnectionError ? new ProviderException(ProviderErrorKind.Connection, $"No server at {_baseUrl}. Is a profile launched?", inner: e) : new ProviderException(ProviderErrorKind.Connection, $"Connection to {_baseUrl} failed: {e.Message}", inner: e);

    private async Task<ProviderException> HttpFailure(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string body;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception e) when (e is IOException or HttpRequestException)
        {
            body = string.Empty;
        }
        int status = (int)response.StatusCode;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new ProviderException(ProviderErrorKind.Auth, $"API key rejected for provider {name}.");
        }

        string detail = ProviderHttp.ErrorMessage(body) ?? $"HTTP {status}";
        if (status == 429)
        {
            return new ProviderException(ProviderErrorKind.RateLimited, $"{name} is rate limiting: {detail}", ProviderHttp.RetryAfter(response));
        }

        if (status >= 500)
        {
            return new ProviderException(ProviderErrorKind.Server, $"{name} failed with HTTP {status}: {detail}", ProviderHttp.RetryAfter(response));
        }

        if (IsContextOverflow(body))
        {
            return new ProviderException(ProviderErrorKind.ContextOverflow, detail);
        }

        return new ProviderException(ProviderErrorKind.BadRequest, detail);
    }

    private ProviderException StreamError(JsonNode error)
    {
        string detail = (string?)error["message"] ?? error.ToJsonString();
        return IsContextOverflow(error.ToJsonString())
            ? new ProviderException(ProviderErrorKind.ContextOverflow, detail)
            : new ProviderException(ProviderErrorKind.Server, $"{name} reported an error mid-stream: {detail}");
    }

    private sealed class ToolCallTracker
    {
        private readonly Dictionary<int, (string Id, int Slot)> _bySourceIndex = [];
        private int _next;
        private int _last = -1;
        private string? _lastId;

        /// <param name="begun">The id and name of a call that starts with this delta, else null.</param>
        public int Slot(int? sourceIndex, string? id, string? name, out (string Id, string Name)? begun)
        {
            begun = null;
            bool starts = id is not null || name is not null;
            if (sourceIndex is { } index && _bySourceIndex.TryGetValue(index, out var known) && (id is null || id == known.Id))
            {
                return _last = known.Slot;
            }

            if (sourceIndex is null && _last >= 0 && (!starts || id == _lastId))
            {
                return _last;
            }

            int slot = _next++;
            string callId = id ?? $"call_{Guid.NewGuid().ToString("N")[..12]}";
            begun = (callId, name ?? string.Empty);
            if (sourceIndex is { } source)
            {
                _bySourceIndex[source] = (callId, slot);
            }

            _lastId = callId;
            return _last = slot;
        }
    }
}
