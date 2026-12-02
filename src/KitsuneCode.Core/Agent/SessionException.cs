namespace KitsuneCode.Core.Agent;

/// <summary>A session can't be opened or changed as asked.</summary>
public class SessionException(string message) : Exception(message);
