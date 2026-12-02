using KitsuneCode.Core.Agent;

namespace KitsuneCode.Core.Storage;

/// <summary>The session database is from a newer <c>kc</c> than this one and may not be written to.</summary>
public sealed class SessionDatabaseException(string message) : SessionException(message);
