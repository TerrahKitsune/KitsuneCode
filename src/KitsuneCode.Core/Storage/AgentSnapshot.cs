namespace KitsuneCode.Core.Storage;

/// <summary>An agent configuration as one session used it, stored once per hash.</summary>
public sealed record AgentSnapshot(string Hash, string Name, string Json);
