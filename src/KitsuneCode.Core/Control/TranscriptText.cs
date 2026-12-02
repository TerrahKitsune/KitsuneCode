using System.Text;
using KitsuneCode.Core.Conversation;

namespace KitsuneCode.Core.Control;

/// <summary>A transcript as plain text, for <c>kc read</c>: each message with its text, and one line per tool call.</summary>
public static class TranscriptText
{
    private const int ToolOutputLines = 3;
    private const string SubagentIndent = "    ";

    /// <summary>
    /// The messages as text. Sub-agent messages in the list (<see cref="Message.SubagentId"/>) are printed under the tool call
    /// that started them, one run after the other, indented.
    /// </summary>
    public static string Render(IEnumerable<Message> messages)
    {
        var all = messages.ToList();
        var runs = all.Where(m => m.SubagentId is not null).GroupBy(m => m.SubagentId!).ToDictionary(g => g.Key, g => g.ToList());
        var text = new StringBuilder();
        foreach (var message in all.Where(m => m.SubagentId is null))
        {
            Append(text, message, string.Empty);
            foreach (var call in message.ToolCalls)
            {
                foreach (var (id, run) in RunsOf(runs, call.CallId))
                {
                    text.Append($"\n{SubagentIndent}sub-agent {id}:\n");
                    foreach (var inner in run)
                    {
                        Append(text, inner, SubagentIndent);
                    }
                }
            }
        }
        return text.ToString();
    }

    /// <summary>The runs of one tool call, by task index: a call of one task is the bare call id, a call of several is <c>callId#task</c>.</summary>
    private static IEnumerable<(string Id, List<Message> Run)> RunsOf(Dictionary<string, List<Message>> runs, string callId) =>
        runs.Where(r => r.Key == callId || r.Key.StartsWith(callId + "#", StringComparison.Ordinal))
            .OrderBy(r => r.Key == callId ? 0 : int.TryParse(r.Key[(callId.Length + 1)..], out int index) ? index : int.MaxValue)
            .Select(r => (r.Key, r.Value));

    private static void Append(StringBuilder text, Message message, string indent)
    {
        if (text.Length > 0)
        {
            text.Append('\n');
        }

        text.Append(indent).Append(Speaker(message));
        if (message.State != MessageState.Complete)
        {
            text.Append($" [{message.State.ToString().ToLowerInvariant()}]");
        }

        text.Append(":\n");
        foreach (var part in message.Parts)
        {
            switch (part)
            {
                case TextPart t when t.Text.Length > 0:
                    if (indent.Length == 0)
                    {
                        text.Append(t.Text.TrimEnd()).Append('\n');
                    }
                    else
                    {
                        foreach (var line in t.Text.TrimEnd().Split('\n'))
                        {
                            text.Append(indent).Append(line.TrimEnd('\r')).Append('\n');
                        }
                    }

                    break;
                case ImagePart:
                    text.Append(indent).Append("[image]\n");
                    break;
                case CompactionPart c:
                    text.Append(indent).Append($"[compaction: {c.Trigger}]\n");
                    break;
                case ToolCallPart call:
                    text.Append(indent).Append($"  · {call.Tool} {OneLine(call.RawInput ?? call.Input.ToString(), 120)} → {call.Status.ToString().ToLowerInvariant()}\n");
                    foreach (var line in call.Output.Split('\n').Take(ToolOutputLines))
                    {
                        text.Append(indent).Append("      ").Append(OneLine(line, 160)).Append('\n');
                    }

                    break;
            }
        }
    }

    /// <summary>Who wrote the message: a synthetic one comes from kc itself, named by what made it, not from the user; a sub-agent's first message is its task.</summary>
    private static string Speaker(Message message)
    {
        if (message.Role == Role.Assistant)
        {
            return "assistant";
        }

        if (message.SubagentId is not null && !message.Synthetic)
        {
            return "task";
        }

        return message.Synthetic ? $"kc ({message.Source ?? "note"})" : "you";
    }

    private static string OneLine(string value, int max)
    {
        string line = value.Replace("\r", string.Empty).Replace('\n', ' ').Trim();
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }
}
