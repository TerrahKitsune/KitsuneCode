using KitsuneCode.Core.Agent;

namespace KitsuneCode.Core.Storage;

/// <summary>The session is open in another <c>kc</c>.</summary>
public sealed class SessionLockedException(string message) : SessionException(message);
