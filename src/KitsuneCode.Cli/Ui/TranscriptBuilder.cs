using System.Text.Json;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;

namespace KitsuneCode.Cli.Ui;

/// <summary>Turns run events (live) and stored messages (on resume) into transcript blocks.</summary>
internal sealed class TranscriptBuilder(List<Block> blocks)
{
    /// <summary>Tool output beyond this is cut in the expanded block; the model's copy is unaffected.</summary>
    private const int DisplayLines = 400;

    /// <summary>Whether reasoning is shown as it comes in (the agent's <c>showReasoning</c>): the latest reasoning block open, the earlier ones closed.</summary>
    public Func<bool> ShowReasoning { get; set; } = () => false;

    /// <summary>A user message. One sent during a run is marked <c>queued</c> until it joins the conversation.</summary>
    public void User(string text, bool queued = false)
    {
        var block = new Block(BlockKind.User) { Status = queued ? "queued" : string.Empty };
        block.Body.Append(text);
        blocks.Add(block);
    }

    /// <summary>Clears the queued mark of the oldest queued message with this text. False when there is none.</summary>
    public bool MarkSent(string text)
    {
        if (blocks.FirstOrDefault(b => b.Kind == BlockKind.User && b.Status == "queued" && b.Body.ToString() == text) is not { } block)
        {
            return false;
        }

        block.Status = string.Empty;
        return true;
    }

    /// <summary>Removes the newest queued block with this text (the message goes back to the input box).</summary>
    public void RemoveQueued(string text)
    {
        if (blocks.LastOrDefault(b => b.Kind == BlockKind.User && b.Status == "queued" && b.Body.ToString() == text) is { } block)
        {
            blocks.Remove(block);
        }
    }

    public void Notice(string text, bool error = false)
    {
        var block = new Block(error ? BlockKind.Error : BlockKind.Notice);
        block.Body.Append(text);
        blocks.Add(block);
    }

    /// <summary>Applies one live event. Returns false for events that don't change blocks.</summary>
    public bool Apply(SessionEvent e)
    {
        switch (e)
        {
            case QueuedMessageSent sent:
                // A message queued while a dialog was open (kc send) was never drawn as queued: it shows up where it joined.
                if (!MarkSent(sent.Text))
                {
                    User(sent.Text);
                }

                return true;
            case ReasoningDelta r:
                var thinking = blocks.LastOrDefault() is { Kind: BlockKind.Reasoning } last ? last : Add(NewReasoning());
                thinking.Body.Append(r.Text);
                thinking.Status = $"{thinking.Body.Length:N0} chars";
                return true;
            case TextDelta t:
                var answer = blocks.LastOrDefault() is { Kind: BlockKind.Answer } a ? a : Add(new Block(BlockKind.Answer));
                answer.Body.Append(t.Text);
                return true;
            case ToolStarted s:
                var tool = Add(new Block(BlockKind.Tool, ToolTitle(s.Tool, s.Input)) { CallId = s.CallId, Status = "running…" });
                tool.Body.Append(Pretty(s.Input));
                return true;
            case ToolFinished f:
                var call = blocks.LastOrDefault(b => b.CallId == f.CallId);
                if (call is null)
                {
                    return false;
                }

                call.Status = $"{StatusMark(f.Status)} {f.Ms:N0} ms{(f.Truncated ? " · truncated" : string.Empty)}";
                call.Body.Append("\n── result ──\n").Append(ForDisplay(f.Output));
                foreach (var image in f.Images)
                {
                    call.Body.Append($"\n[image {image.Size}]");
                }

                return true;
            case SubAgentProgress p:
                if (blocks.LastOrDefault(b => b.CallId == CallOf(p.SubagentId)) is not { Status: ['r', ..] } running)
                {
                    return false;
                }

                running.Tasks[TaskOf(p.SubagentId)] = (p.Steps, p.ToolCalls, p.Done);
                running.Status = "running… " + string.Join(" · ", running.Tasks.Select(t => running.Tasks.Count == 1 ? Steps(t.Value) : $"task {t.Key}: {Steps(t.Value)}"));
                return true;
            case UsageReported u when u.Usage.Finish == "length":
                Notice("Reply cut off by the output limit.");
                return true;
            case CompactionHappened c:
                var compacted = Add(new Block(BlockKind.Compaction, $"Compacted ({c.Trigger})") { Status = $"{c.Summary.Length:N0} chars" });
                compacted.Body.Append(c.Summary);
                return true;
            case LimitHit l:
                Notice($"Run limit {l.Limit} reached; the run stopped. Typing carries on with a fresh count.");
                return true;
            case RunError { Retryable: false } err:
                Notice(err.Message, error: true);
                return true;
            case Core.Events.Notice n:
                Notice(n.Message);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Rebuilds the transcript of a stored session, blocks collapsed.</summary>
    public void Restore(IEnumerable<Message> messages)
    {
        foreach (var m in messages)
        {
            if (m.Role == Role.User)
            {
                if (m.Synthetic)
                {
                    Notice($"({m.Source ?? "note"}) {m.Text}");
                }
                else
                {
                    User(m.Text);
                }

                continue;
            }
            foreach (var part in m.Parts)
            {
                switch (part)
                {
                    case ReasoningPart r when r.Text.Length > 0:
                        var thinking = Add(new Block(BlockKind.Reasoning, "Thinking") { Status = $"{r.Text.Length:N0} chars" });
                        thinking.Body.Append(r.Text);
                        break;
                    case TextPart t:
                        Add(new Block(BlockKind.Answer)).Body.Append(t.Text);
                        break;
                    case ToolCallPart c:
                        var tool = Add(new Block(BlockKind.Tool, ToolTitle(c.Tool, c.Input))
                        {
                            CallId = c.CallId,
                            Status = $"{StatusMark(c.Status.ToString().ToLowerInvariant())} {c.Ms ?? 0:N0} ms",
                        });
                        tool.Body.Append(Pretty(c.Input)).Append("\n── result ──\n").Append(ForDisplay(c.Output));
                        foreach (var image in c.Images)
                        {
                            tool.Body.Append($"\n[image {image.Size}]");
                        }

                        break;
                    case CompactionPart k:
                        var compacted = Add(new Block(BlockKind.Compaction, $"Compacted ({k.Trigger})") { Status = $"{k.Summary.Length:N0} chars" });
                        compacted.Body.Append(k.Summary);
                        break;
                }
            }
            if (m.State == MessageState.Interrupted)
            {
                Notice("Interrupted: this reply was cut off when KitsuneCode stopped.");
            }
            else if (m.State == MessageState.Incomplete)
            {
                Notice($"Incomplete: {m.Error}");
            }
            else if (m.Finish == "length")
            {
                Notice("Reply cut off by the output limit.");
            }
        }
    }

    /// <summary>
    /// A tool block's header: the tool and the argument that says most about the call. For <c>bash</c> that is the description the model
    /// gave, when it gave one; the command is in the expanded block.
    /// </summary>
    internal static string ToolTitle(string tool, JsonElement input)
    {
        string? detail = null;
        string[] keys = tool == "bash" ? ["description", "command"] : ["command", "filePath", "pattern", "path", "code", "description"];
        if (input.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in keys)
            {
                if (input.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
                {
                    detail = v.GetString();
                    break;
                }
            }
        }

        if (tool == "subagent"
            && input.ValueKind == JsonValueKind.Object
            && input.TryGetProperty("tasks", out var tasks)
            && tasks.ValueKind == JsonValueKind.Array
            && tasks.GetArrayLength() > 0
            && tasks[0].ValueKind == JsonValueKind.String)
        {
            detail = tasks.GetArrayLength() == 1 ? tasks[0].GetString() : $"{tasks.GetArrayLength()} tasks: {tasks[0].GetString()}";
        }

        detail = detail?.ReplaceLineEndings(" ");
        if (detail is { Length: > 80 })
        {
            detail = detail[..77] + "...";
        }

        return detail is null ? tool : $"{tool}  {detail}";
    }

    /// <summary>The tool call id of a sub-agent id (<c>call_abc</c> or <c>call_abc#2</c>).</summary>
    private static string CallOf(string subagentId) => subagentId.Contains('#') ? subagentId[..subagentId.LastIndexOf('#')] : subagentId;

    private static int TaskOf(string subagentId) => subagentId.Contains('#') && int.TryParse(subagentId[(subagentId.LastIndexOf('#') + 1)..], out int task) ? task : 1;

    private static string Steps((int Steps, int ToolCalls, bool Done) t) => $"{(t.Done ? "done, " : string.Empty)}{t.Steps} step{(t.Steps == 1 ? string.Empty : "s")}";

    private static string StatusMark(string status) => status switch { "ok" => "✓", "denied" => "⊘ denied", _ => "✗" };

    private static string Pretty(JsonElement input) =>
        input.ValueKind == JsonValueKind.Undefined
            ? string.Empty
            : JsonSerializer.Serialize(input, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static string ForDisplay(string output)
    {
        var lines = output.Split('\n');
        return lines.Length <= DisplayLines ? output : string.Join('\n', lines.Take(DisplayLines)) + $"\n… ({lines.Length - DisplayLines} more lines)";
    }

    private Block NewReasoning()
    {
        bool show = ShowReasoning();
        if (show)
        {
            foreach (var earlier in blocks.Where(b => b.Kind == BlockKind.Reasoning))
            {
                earlier.Expanded = false;
            }
        }

        return new Block(BlockKind.Reasoning, "Thinking") { Expanded = show };
    }

    private Block Add(Block block)
    {
        blocks.Add(block);
        return block;
    }
}
