namespace KitsuneCode.Core.Providers;

/// <summary>A provider whose server can say which model it has loaded (llama.cpp).</summary>
public interface ILoadedModelLookup
{
    /// <summary>What the server says about the loaded model; <paramref name="askSlots"/> also asks <c>/slots</c> for the context when <c>/props</c> has none. Throws when the server can't be asked.</summary>
    Task<LoadedModelInfo> LoadedModelAsync(CancellationToken cancellationToken, bool askSlots = false);

    /// <summary>The id of the first model the server lists on <c>/models</c>; null when it lists none or answers with an error. Throws when the server can't be reached.</summary>
    Task<string?> FirstListedModelAsync(CancellationToken cancellationToken);
}
