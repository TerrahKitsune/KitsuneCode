namespace KitsuneCode.Core.Config;

/// <summary>The file isn't an opencode config kc can read; the message says why and goes to the user as it is.</summary>
public sealed class OpencodeImportException(string message) : Exception(message);
