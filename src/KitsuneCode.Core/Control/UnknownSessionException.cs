using KitsuneCode.Core.Agent;

namespace KitsuneCode.Core.Control;

/// <summary>No session has this id.</summary>
public sealed class UnknownSessionException(string sessionId) : SessionException($"No session {sessionId}.");
