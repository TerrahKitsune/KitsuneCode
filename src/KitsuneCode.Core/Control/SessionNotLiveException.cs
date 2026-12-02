using KitsuneCode.Core.Agent;

namespace KitsuneCode.Core.Control;

/// <summary>The session is known but no <c>kc</c> has it open.</summary>
public sealed class SessionNotLiveException(string sessionId) : SessionException($"Session {sessionId} is not live.");
