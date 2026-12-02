namespace KitsuneCode.Core.Agent;

/// <summary>Runs on the history as it is, adding no message (<c>/continue</c>), when the model still owes a reply.</summary>
public sealed record ContinueRun : SessionCommand;
