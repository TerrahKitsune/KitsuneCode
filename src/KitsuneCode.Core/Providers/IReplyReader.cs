namespace KitsuneCode.Core.Providers;

/// <summary>Reads the stream of one model call in a provider's own format. <see cref="ProviderPipeline"/> feeds it the stream's events.</summary>
internal interface IReplyReader
{
    /// <summary>Nothing more is read from the stream.</summary>
    bool IsOver { get; }

    /// <summary>The reply was finished by the provider. A stream that ends before it is has dropped.</summary>
    bool IsComplete { get; }

    /// <summary>What one event of the stream says. An event that can't be read may throw anything; the pipeline reports it.</summary>
    IReadOnlyList<ProviderEvent> Read(string data);

    /// <summary>What was held back while reading, once the stream is over: it belongs to the reply even when the stream dropped.</summary>
    IReadOnlyList<ProviderEvent> Rest();

    /// <summary>How the call ended and what it used.</summary>
    CallFinished Finished();
}
