namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>A tool argument was missing or of the wrong type; the message goes back to the model.</summary>
public sealed class ToolArgumentException(string message) : Exception(message);
