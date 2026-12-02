namespace KitsuneCode.Core.Agent;

/// <summary>Reads the session's agent again after its file changed; the model and effort stay.</summary>
public sealed record ReloadAgent : SessionCommand;
