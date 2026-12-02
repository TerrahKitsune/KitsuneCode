namespace KitsuneCode.Core.Agent;

public sealed record SendMessage(string Text, IReadOnlyList<Tools.ToolImage>? Images = null) : SessionCommand;
