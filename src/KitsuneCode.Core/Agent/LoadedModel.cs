using KitsuneCode.Core.Logging;
using KitsuneCode.Core.Providers;

namespace KitsuneCode.Core.Agent;

/// <summary>
/// What the server of a session's model said about the model it has loaded: its name, whether it takes images, its context window,
/// its slots and its reasoning levels. It is asked once per model chosen in the session, in the background, and an answer that
/// comes back after another model was chosen is dropped.
/// </summary>
internal sealed class LoadedModel
{
    private readonly Lock _lock = new();

    /// <summary>Replaced whole under <see cref="_lock"/>, so a reader on another thread always sees one answer, never parts of two.</summary>
    private volatile Facts _facts = new(null, null, null, null, null, null);

    /// <summary>The question to the server that is under way, or the last one that was. A failed one leaves no answer and isn't asked again until the model changes.</summary>
    public Task Lookup { get; set; } = Task.CompletedTask;

    /// <summary>The model, by the name it was chosen with, that the answers are about.</summary>
    public string? Alias => _facts.Alias;

    public string? Name => _facts.Name;

    public bool? Vision => _facts.Vision;

    public int? ContextWindow => _facts.ContextWindow;

    public int? Slots => _facts.Slots;

    /// <summary>The reasoning levels, lowest to highest.</summary>
    public IReadOnlyList<string>? ReasoningLevels => _facts.ReasoningLevels;

    /// <summary>Forgets the answers when <paramref name="alias"/> is another model than they are about; false when it is the same one.</summary>
    public bool StartOver(string alias)
    {
        lock (_lock)
        {
            if (alias == _facts.Alias)
            {
                return false;
            }

            _facts = new Facts(alias, null, null, null, null, null);
        }

        Lookup = Task.CompletedTask;
        return true;
    }

    /// <summary>Runs <paramref name="take"/> unless another model than <paramref name="alias"/> was chosen meanwhile, and none can be while it runs.</summary>
    public bool IfStillFor(string alias, Action take)
    {
        lock (_lock)
        {
            if (_facts.Alias != alias)
            {
                return false;
            }

            take();
            return true;
        }
    }

    public void TakeSlots(string alias, int? slots) => IfStillFor(alias, () => _facts = _facts with { Slots = slots });

    /// <summary>Takes what another session already learned about the same model, instead of asking again.</summary>
    public void TakeFrom(LoadedModel other)
    {
        lock (_lock)
        {
            _facts = other._facts with { ReasoningLevels = null };
        }
    }

    /// <summary>Asks <paramref name="lookup"/> in the background. <paramref name="answered"/> runs once an answer for <paramref name="alias"/> is in.</summary>
    public void Ask(string alias, string provider, ILoadedModelLookup lookup, bool askSlots, FileLog log, Action answered)
    {
        Lookup = Task.Run(async () =>
        {
            LoadedModelInfo info;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                info = await lookup.LoadedModelAsync(timeout.Token, askSlots);
            }
            catch (Exception e)
            {
                log.Write($"could not read the loaded model from {provider}: {e.Message}");
                return;
            }

            if (IfStillFor(alias, () => _facts = new Facts(alias, info.Name, info.Vision, info.ContextWindow, info.Slots, info.ReasoningLevels)))
            {
                answered();
            }
        });
    }

    private sealed record Facts(string? Alias, string? Name, bool? Vision, int? ContextWindow, int? Slots, IReadOnlyList<string>? ReasoningLevels);
}
