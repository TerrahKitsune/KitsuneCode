using System.Runtime.CompilerServices;
using KitsuneCode.Core.Providers;

namespace KitsuneCode.Tests.Agent;

/// <summary>A provider that plays back scripted calls and keeps every request.</summary>
internal sealed class ScriptedProvider : IChatProvider, IProviderFactory, ILoadedModelLookup
{
    private readonly Queue<Func<CancellationToken, IAsyncEnumerable<ProviderEvent>>> _calls = new();
    private readonly Lock _gate = new();

    public List<ChatRequest> Requests { get; } = [];

    /// <summary>What the server reports as loaded; null means it doesn't say, and <see cref="LookupFails"/> means it can't be asked.</summary>
    public string? LoadedModel { get; set; }

    /// <summary>What the server reports about images; null means it doesn't say.</summary>
    public bool? LoadedVision { get; set; }

    /// <summary>What the server reports as the context per slot and the slot count; null means it doesn't say.</summary>
    public int? LoadedContext { get; set; }
    public int? LoadedSlots { get; set; }
    public IReadOnlyList<string>? LoadedLevels { get; set; }
    public int? LoadedOutputLimit { get; set; }
    public string? LoadedReasoningFormat { get; set; }
    public bool LookupFails { get; set; }
    public int Lookups { get; private set; }

    /// <summary>When set, the lookup waits for it, like a slow server.</summary>
    public Task? LookupWait { get; set; }

    /// <summary>The first id the server lists on /models; null means it lists none.</summary>
    public string? ListedModel { get; set; }

    public async Task<LoadedModelInfo> LoadedModelAsync(CancellationToken cancellationToken, bool askSlots = false)
    {
        Lookups++;
        if (LookupWait is { } wait)
        {
            await wait;
        }

        return LookupFails ? throw new HttpRequestException("connection refused") : new LoadedModelInfo(LoadedModel, LoadedVision, LoadedContext, LoadedSlots, LoadedLevels, LoadedOutputLimit, LoadedReasoningFormat);
    }

    public Task<string?> FirstListedModelAsync(CancellationToken cancellationToken) =>
        LookupFails ? throw new HttpRequestException("connection refused") : Task.FromResult(ListedModel);

    public IChatProvider For(string providerName) => this;

    public ScriptedProvider Reply(params ProviderEvent[] events)
    {
        _calls.Enqueue(ct => Play(events, null, ct));
        return this;
    }

    public ScriptedProvider Text(string text, string finish = "stop") =>
        Reply(new TextChunk(text), new CallFinished(finish, new ProviderUsage(100, 10, 5, null, null, null)));

    public ScriptedProvider ToolCall(string tool, string arguments, string callId = "call-1") =>
        Reply(new ToolCallBegun(0, callId, tool), new ToolCallArguments(0, arguments), new CallFinished("tool_calls", new ProviderUsage(100, 10, 5, null, null, null)));

    /// <summary>Streams <paramref name="events"/>, then fails with <paramref name="error"/>.</summary>
    public ScriptedProvider Fail(Exception error, params ProviderEvent[] events)
    {
        _calls.Enqueue(ct => Play(events, error, ct));
        return this;
    }

    /// <summary>A call that streams one chunk and then waits until it is cancelled.</summary>
    public ScriptedProvider Hang()
    {
        _calls.Enqueue(Hanging);
        return this;
    }

    /// <summary>A call that streams <paramref name="first"/>, waits until <paramref name="gate"/> is done, then streams <paramref name="rest"/> and finishes.</summary>
    public ScriptedProvider Paused(string first, Task gate, string rest)
    {
        _calls.Enqueue(ct => Pausing(first, gate, rest, ct));
        return this;
    }

    public IAsyncEnumerable<ProviderEvent> StreamAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        Func<CancellationToken, IAsyncEnumerable<ProviderEvent>> call;

        // Sub-agents run in parallel against one provider.
        lock (_gate)
        {
            Requests.Add(request);
            call = _calls.Count > 0 ? _calls.Dequeue() : throw new InvalidOperationException("no scripted call left");
        }

        return call(cancellationToken);
    }

    private static async IAsyncEnumerable<ProviderEvent> Play(ProviderEvent[] events, Exception? error, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var e in events)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return e;
        }
        if (error is not null)
        {
            throw error;
        }
    }

    private static async IAsyncEnumerable<ProviderEvent> Pausing(string first, Task gate, string rest, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return new TextChunk(first);
        await gate.WaitAsync(ct);
        yield return new TextChunk(rest);
        yield return new CallFinished("stop", new ProviderUsage(100, 10, 5, null, null, null));
    }

    private static async IAsyncEnumerable<ProviderEvent> Hanging([EnumeratorCancellation] CancellationToken ct)
    {
        yield return new TextChunk("working");
        await Task.Delay(Timeout.Infinite, ct);
    }
}
