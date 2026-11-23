using System.Text;
using KitsuneCode.Core.Conversation;

namespace KitsuneCode.Core.Control;

/// <summary>A transcript as plain text, for <c>kc read</c>: each message with its text, and one line per tool call.</summary>
public static class TranscriptText
{
    const int ToolOutputLines = 3;

    public static string Render(IEnumerable<Message> messages)
    {
        var text = new StringBuilder();
        foreach (var message in messages)
        {
            if (text.Length > 0) text.Append('\n');
            text.Append(Speaker(message));
            if (message.State != MessageState.Complete) text.Append($" [{message.State.ToString().ToLowerInvariant()}]");
            text.Append(":\n");
            foreach (var part in message.Parts)
            {
                switch (part)
                {
                    case TextPart t when t.Text.Length > 0:
                        text.Append(t.Text.TrimEnd()).Append('\n');
                        break;
                    case ImagePart:
                        text.Append("[image]\n");
                        break;
                    case CompactionPart c:
                        text.Append($"[compaction: {c.Trigger}]\n");
                        break;
                    case ToolCallPart call:
                        text.Append($"  · {call.Tool} {OneLine(call.RawInput ?? call.Input.ToString(), 120)} → {call.Status.ToString().ToLowerInvariant()}\n");
                        foreach (var line in call.Output.Split('\n').Take(ToolOutputLines)) text.Append("      ").Append(OneLine(line, 160)).Append('\n');
                        break;
                }
            }
        }
        return text.ToString();
    }

    /// <summary>Who wrote the message: a synthetic one comes from kc itself, named by what made it, not from the user.</summary>
    static string Speaker(Message message)
    {
        if (message.Role == Role.Assistant) return "assistant";
        return message.Synthetic ? $"kc ({message.Source ?? "note"})" : "you";
    }

    static string OneLine(string value, int max)
    {
        string line = value.Replace("\r", "").Replace('\n', ' ').Trim();
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }
}
