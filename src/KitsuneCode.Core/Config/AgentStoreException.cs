namespace KitsuneCode.Core.Config;

/// <summary>A change to an agent's file that can't be made; the message goes to the user as it is.</summary>
public sealed class AgentStoreException(string message) : Exception(message);
