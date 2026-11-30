using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;

namespace KitsuneCode.Core.Agent;

/// <summary>A turn taken back by <c>/undo</c>: the prompt to put back in the input box, and the files its tools changed.</summary>
public sealed record UndoneTurn(string Prompt, IReadOnlyList<string> ChangedFiles);

/// <summary>The turn <c>/undo</c> would take back, for its confirmation: the prompt, and the messages that go with it, the prompt included (0 for a prompt that was never stored).</summary>
public sealed record TurnToUndo(string Prompt, int MessageCount);

public sealed partial class AgentSession
{
    static readonly string[] FileChangingTools = ["write", "edit"];

    int _outputLimitRetries;

    /// <summary>
    /// A reply that reached <c>maxOutputTokens</c> (finish <c>length</c>, no tool call): when the agent says <c>retry</c> and
    /// the count allows, the agent's message goes in as a synthetic user message and the loop asks again. A cut-off
    /// with no answer text (reasoning only) is marked incomplete, so it stays in the store but is never sent again;
    /// a partial answer stays in the conversation. A real user message resets the count (<see cref="RunAsync"/>).
    /// </summary>
    bool TryRetryAfterOutputLimit(Message reply)
    {
        var policy = Agent.Config.OnOutputLimit;
        if (policy.Action != OutputLimitAction.Retry || _outputLimitRetries >= policy.MaxRetries) return false;
        _outputLimitRetries++;
        if (reply.Text.Trim().Length == 0)
        {
            reply.State = MessageState.Incomplete;
            reply.Error = "Output limit reached with no answer; this reasoning is not sent again.";
            _services.Store.UpdateMessage(reply);
        }
        Notify($"Output limit reached; asking the model to carry on ({_outputLimitRetries}/{policy.MaxRetries}): {policy.Message}");
        AddUserMessage(policy.Message, synthetic: true, source: "output limit");
        return true;
    }

    /// <summary>
    /// Deletes every message of the session (<c>/clear</c>): the store, the context and the usage. The id, title,
    /// folder, agent and model stay, and the session stays stored. The caller runs the SessionStart hooks (source
    /// <c>clear</c>) afterwards.
    /// </summary>
    public void Clear()
    {
        _services.Store.DeleteMessagesFrom(Id, 0);
        lock (_messagesLock) _messages.Clear();
        _unstoredPrompt = null;
        LastUsage = null;
        HookContext = null;
        _titleAttempted = true;
        _contextTokens = 0;
        _pendingChars = SystemPrompt.Length;
        Log.Write("session cleared");
    }

    /// <summary>
    /// The prompt of the last run when that run ended before storing it (the provider was offline, the run failed or was
    /// cancelled early). The user saw it sent, so <c>/undo</c> takes it back before any stored turn.
    /// </summary>
    string? _unstoredPrompt;

    /// <summary>What <see cref="UndoLastTurn"/> would take back, without taking it: the prompt and how many messages go, the prompt included. Null when there is no turn.</summary>
    public TurnToUndo? LastTurn()
    {
        if (_unstoredPrompt is { } unstored) return new TurnToUndo(unstored, 0);
        var prompt = LastPrompt();
        return prompt is null ? null : new TurnToUndo(prompt.Text, _messages.Count - _messages.IndexOf(prompt));
    }

    Message? LastPrompt() => _messages.LastOrDefault(m => m.Role == Role.User && !m.Synthetic);

    /// <summary>
    /// Deletes the last user message and everything after it (<c>/undo</c>). Null when there is no turn to take back.
    /// Files the turn changed are not reverted; their paths are returned so the user can check them. A prompt the last
    /// run never stored is taken back first, and deletes nothing.
    /// </summary>
    public UndoneTurn? UndoLastTurn()
    {
        if (_unstoredPrompt is { } unstored)
        {
            _unstoredPrompt = null;
            Log.Write("undid a prompt that was never stored");
            return new UndoneTurn(unstored, []);
        }
        var prompt = LastPrompt();
        if (prompt is null) return null;
        int index = _messages.IndexOf(prompt);
        var removed = _messages.Skip(index).ToList();
        var files = removed.SelectMany(m => m.ToolCalls)
            .Where(c => FileChangingTools.Contains(c.Tool) && c.Input.ValueKind == JsonValueKind.Object
                        && c.Input.TryGetProperty("filePath", out var p) && p.ValueKind == JsonValueKind.String)
            .Select(c => c.Input.GetProperty("filePath").GetString()!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        _services.Store.DeleteMessagesFrom(Id, prompt.Seq);
        lock (_messagesLock) _messages.RemoveRange(index, removed.Count);
        LastUsage = _services.Store.Usage(Id).LastOrDefault(u => u.Purpose.Length == 0);
        InitContextEstimate();
        Log.Write($"undid the last turn ({removed.Count} messages)");
        return new UndoneTurn(prompt.Text, files);
    }
}
