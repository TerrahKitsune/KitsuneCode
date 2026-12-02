using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;

namespace KitsuneCode.Core.Providers;

/// <summary>
/// Anthropic Messages API on plain <c>HttpClient</c>: SSE streaming, tool use, thinking blocks (signatures and redacted
/// blocks sent back unchanged to the same model), effort, prompt caching on the tools, system prompt and the latest
/// message, and 429/529 honouring <c>retry-after</c>.
/// </summary>
public sealed class AnthropicProvider(string name, ProviderConfig config, HttpClient http) : IChatProvider
{
    public const string ApiVersion = "2026-10-21";
    private const string DefaultBaseUrl = "https://api.anthropic.com/v1";

    private readonly string _baseUrl = (config.Address ?? DefaultBaseUrl).TrimEnd('/');

    private string Name => name;

    public async IAsyncEnumerable<ProviderEvent> StreamAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/messages")
        {
            Content = new StringContent(BuildBody(request).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        message.Headers.Add("anthropic-version", ApiVersion);
        if (config.ApiKey is { } key)
        {
            string value;
            try
            {
                value = key.Resolve();
            }
            catch (SecretException e)
            {
                throw new ProviderException(ProviderErrorKind.Config, $"Provider {name}: {e.Message}");
            }
            message.Headers.Add("x-api-key", value);
        }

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
            var state = new StreamState(this);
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
                    if (state.Read(events.Current.Data) is { } item)
                    {
                        yield return item;
                    }

                    if (state.Stopped)
                    {
                        break;
                    }
                }
            }
            finally
            {
                await events.DisposeAsync();
            }
            if (!state.Stopped)
            {
                throw new ProviderException(ProviderErrorKind.StreamDropped, $"The stream from {name} ended before the reply finished.");
            }

            yield return state.Finished();
        }
    }

    private static ProviderEvent? BlockStart(int index, JsonNode block) => (string?)block["type"] switch
    {
        "tool_use" => new ToolCallBegun(index, (string)block["id"]!, (string)block["name"]!),
        "redacted_thinking" => new ReasoningRedacted((string)block["data"]!),
        "thinking" when ((string?)block["thinking"])?.Length > 0 => new ReasoningChunk((string)block["thinking"]!),
        "text" when ((string?)block["text"])?.Length > 0 => new TextChunk((string)block["text"]!),
        _ => null,
    };

    private static ProviderEvent? Delta(int index, JsonNode delta) => (string?)delta["type"] switch
    {
        "text_delta" => new TextChunk((string)delta["text"]!),
        "thinking_delta" => new ReasoningChunk((string)delta["thinking"]!),
        "signature_delta" => new ReasoningSigned((string)delta["signature"]!),
        "input_json_delta" when ((string?)delta["partial_json"])?.Length > 0 => new ToolCallArguments(index, (string)delta["partial_json"]!),
        _ => null,
    };

    private static string NormalizeFinish(string? stop) => stop switch
    {
        "tool_use" => "tool_calls",

        // The window ran out before the reply did: for the loop that is the same as the output limit, and it checks which of the two it was.
        "max_tokens" or "model_context_window_exceeded" => "length",
        _ => "stop",
    };

    /// <summary>A tool result's content: its text, and for a vision model image blocks with the images.</summary>
    private static JsonNode ToolResultContent(ToolCallPart call, bool vision)
    {
        if (!vision || call.Images.Count == 0)
        {
            return JsonValue.Create(call.Output);
        }

        var sendable = ToolImages.For(call, ToolImages.AnthropicTypes);
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = sendable.Text });
        foreach (var (mime, data) in sendable.Images)
            content.Add(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = mime, ["data"] = data } });
        return content;
    }

    private static bool IsContextOverflow(string message) =>
        message.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase)
        || message.Contains("context window", StringComparison.OrdinalIgnoreCase)
        || message.Contains("exceed context limit", StringComparison.OrdinalIgnoreCase);

    private JsonObject BuildBody(ChatRequest request)
    {
        var body = new JsonObject
        {
            ["model"] = request.Model.Id,
            ["max_tokens"] = request.Config.MaxOutputTokens,
            ["stream"] = true,
            ["system"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = request.SystemPrompt, ["cache_control"] = Ephemeral() }),
            ["messages"] = Messages(request),
        };
        if (request.Tools.Count > 0)
        {
            var tools = new JsonArray([
                .. request.Tools.Select(t => (JsonNode)new JsonObject
            {
                ["name"] = t.Name, ["description"] = t.Description, ["input_schema"] = JsonNode.Parse(t.Parameters.GetRawText()),
            })
            ]);
            tools[^1]!["cache_control"] = Ephemeral();
            body["tools"] = tools;
            if (request.NoToolCalls)
            {
                body["tool_choice"] = new JsonObject { ["type"] = "none" };
            }
        }
        if (request.Config.ReasoningLevels is { Budgets: { } budgets })
        {
            if (request.ReasoningEffort is { } level && budgets.TryGetValue(level, out int budget))
            {
                body["thinking"] = new JsonObject { ["type"] = "enabled", ["budget_tokens"] = budget };
            }
        }
        else if (request.Config.ReasoningLevels is not null)
        {
            body["thinking"] = new JsonObject { ["type"] = "adaptive", ["display"] = "summarized" };
            if (request.ReasoningEffort is { } effort)
            {
                body["output_config"] = new JsonObject { ["effort"] = effort };
            }
        }
        return body;
    }

    /// <summary>A cache marker: the default lifetime of five minutes unless the provider is set to an hour (<c>cacheLifetime</c>).</summary>
    private JsonObject Ephemeral() => config.CacheLifetime == CacheLifetime.OneHour ? new() { ["type"] = "ephemeral", ["ttl"] = "1h" } : new() { ["type"] = "ephemeral" };

    /// <summary>
    /// The history as Anthropic messages: tool results go back as <c>tool_result</c> blocks in the next user message,
    /// consecutive user turns are merged, and signed or redacted thinking blocks go back unchanged even after a switch
    /// between Anthropic models (the API drops the ones the current model can't read).
    /// </summary>
    private JsonArray Messages(ChatRequest request)
    {
        var messages = new JsonArray();
        JsonArray? pendingUser = null;

        JsonArray UserContent()
        {
            if (pendingUser is null)
            {
                pendingUser = [];
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = pendingUser });
            }
            return pendingUser;
        }

        foreach (var m in request.Messages)
        {
            if (m.Role == Role.User)
            {
                var attached = m.Parts.OfType<ImagePart>().Select(p => p.Image).ToList();
                var sendable = attached.Count == 0 ? null : request.Vision ? ToolImages.For(m.Text, attached, ToolImages.AnthropicTypes) : new ToolImages.Sendable(m.Text + string.Concat(attached.Select(i => ToolImages.NL + i.Placeholder)), []);
                string userText = sendable?.Text ?? m.Text;
                UserContent().Add(new JsonObject { ["type"] = "text", ["text"] = string.IsNullOrWhiteSpace(userText) ? "(empty)" : userText });
                foreach (var (mime, data) in sendable?.Images ?? [])
                    UserContent().Add(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = mime, ["data"] = data } });
                continue;
            }
            pendingUser = null;
            var content = new JsonArray();
            foreach (var part in m.Parts)
            {
                switch (part)
                {
                    case ReasoningPart { Redacted: { } data }:
                        content.Add(new JsonObject { ["type"] = "redacted_thinking", ["data"] = data });
                        break;
                    case ReasoningPart { Signature: { } signature } r:
                        content.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = r.Text, ["signature"] = signature });
                        break;
                    case TextPart t when !string.IsNullOrWhiteSpace(t.Text):
                        content.Add(new JsonObject { ["type"] = "text", ["text"] = t.Text });
                        break;
                    case ToolCallPart c:
                        content.Add(new JsonObject
                        {
                            ["type"] = "tool_use", ["id"] = c.CallId, ["name"] = c.Tool,
                            ["input"] = c.Input.ValueKind == JsonValueKind.Object ? JsonNode.Parse(c.Input.GetRawText()) : new JsonObject(),
                        });
                        break;
                }
            }
            if (content.Count == 0)
            {
                content.Add(new JsonObject { ["type"] = "text", ["text"] = "(empty reply)" });
            }

            messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = content });
            foreach (var c in m.ToolCalls)
            {
                UserContent().Add(new JsonObject
                {
                    ["type"] = "tool_result", ["tool_use_id"] = c.CallId, ["content"] = ToolResultContent(c, request.Vision),
                    ["is_error"] = c.Status != ToolStatus.Ok,
                });
            }
        }

        // Cache the conversation so far: a breakpoint on the last block of the last message, which can't be a thinking block.
        if (messages.LastOrDefault()?["content"] is JsonArray last && last.LastOrDefault(b => b?["type"]?.GetValue<string>() is not ("thinking" or "redacted_thinking")) is JsonObject cacheable)
        {
            cacheable["cache_control"] = Ephemeral();
        }

        return messages;
    }

    private ProviderException ConnectionFailure(Exception e) =>
        e is TaskCanceledException ? new ProviderException(ProviderErrorKind.Connection, $"Connection to {_baseUrl} timed out.", inner: e) : e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused } || (e as HttpRequestException)?.HttpRequestError == HttpRequestError.ConnectionError ? new ProviderException(ProviderErrorKind.Connection, $"No server at {_baseUrl}.", inner: e) : new ProviderException(ProviderErrorKind.Connection, $"Connection to {_baseUrl} failed: {e.Message}", inner: e);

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
        var retryAfter = ProviderHttp.RetryAfter(response);
        if (status == 429)
        {
            return new ProviderException(ProviderErrorKind.RateLimited, $"{name} is rate limiting: {detail}", retryAfter);
        }

        if (status == 529)
        {
            return new ProviderException(ProviderErrorKind.Server, $"{name} is overloaded: {detail}", retryAfter);
        }

        if (status >= 500)
        {
            return new ProviderException(ProviderErrorKind.Server, $"{name} failed with HTTP {status}: {detail}", retryAfter);
        }

        if (IsContextOverflow(detail))
        {
            return new ProviderException(ProviderErrorKind.ContextOverflow, detail);
        }

        return new ProviderException(ProviderErrorKind.BadRequest, detail);
    }

    private ProviderException StreamError(JsonNode? error)
    {
        string type = (string?)error?["type"] ?? "error";
        string detail = (string?)error?["message"] ?? type;
        return type switch
        {
            "overloaded_error" => new ProviderException(ProviderErrorKind.Server, $"{name} is overloaded: {detail}"),
            "rate_limit_error" => new ProviderException(ProviderErrorKind.RateLimited, $"{name} is rate limiting: {detail}"),
            "api_error" => new ProviderException(ProviderErrorKind.Server, $"{name} reported an error mid-stream: {detail}"),
            _ when IsContextOverflow(detail) => new ProviderException(ProviderErrorKind.ContextOverflow, detail),
            _ => new ProviderException(ProviderErrorKind.BadRequest, detail),
        };
    }

    /// <summary>What one stream has said so far. An event that can't be read is a retryable provider error.</summary>
    private sealed class StreamState(AnthropicProvider provider)
    {
        private long _input;
        private long _cacheRead;
        private long _cacheWrite;
        private long _output;
        private string? _stop;

        public bool Stopped { get; private set; }

        public ProviderEvent? Read(string json)
        {
            try
            {
                var data = JsonNode.Parse(json)!;
                switch ((string?)data["type"])
                {
                    case "message_start":
                        var usage = data["message"]?["usage"];
                        _input = (long?)usage?["input_tokens"] ?? 0;
                        _cacheRead = (long?)usage?["cache_read_input_tokens"] ?? 0;
                        _cacheWrite = (long?)usage?["cache_creation_input_tokens"] ?? 0;
                        _output = (long?)usage?["output_tokens"] ?? 0;
                        return null;
                    case "content_block_start":
                        return BlockStart((int)data["index"]!, data["content_block"]!);
                    case "content_block_delta":
                        return Delta((int)data["index"]!, data["delta"]!);
                    case "message_delta":
                        _stop = (string?)data["delta"]?["stop_reason"] ?? _stop;

                        // The usage of message_delta is cumulative and wins over message_start's wherever it has a field: some servers (QwenCloud's
                        // Anthropic-compatible one) send a rough input count at the start and the real input and cache numbers at the end.
                        var final = data["usage"];
                        _input = (long?)final?["input_tokens"] ?? _input;
                        _cacheRead = (long?)final?["cache_read_input_tokens"] ?? _cacheRead;
                        _cacheWrite = (long?)final?["cache_creation_input_tokens"] ?? _cacheWrite;
                        _output = (long?)final?["output_tokens"] ?? _output;
                        return null;
                    case "message_stop":
                        Stopped = true;
                        return null;
                    case "error":
                        throw provider.StreamError(data["error"]);
                    default:
                        return null;
                }
            }
            catch (Exception e) when (e is not ProviderException)
            {
                throw new ProviderException(ProviderErrorKind.Server, $"{provider.Name} sent a stream event that can't be read ({e.Message}).", inner: e);
            }
        }

        public CallFinished Finished() =>
            _stop == "refusal" ? throw new ProviderException(ProviderErrorKind.BadRequest, $"{provider.Name} declined to answer (stop reason: refusal).") : new(NormalizeFinish(_stop), new ProviderUsage(_input + _cacheRead + _cacheWrite, _cacheRead, _output, null, _cacheWrite, null));
    }
}
