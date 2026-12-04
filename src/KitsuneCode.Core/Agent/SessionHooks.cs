using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Hooks;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Core.Agent;

/// <summary>
/// The hooks of a session's agent at the points of a session they run at: its start, the end of a turn, before and after a tool,
/// before and after a compaction. It builds what each hook is told and reads what it answers.
/// </summary>
internal sealed class SessionHooks(AgentSession session)
{
    private HookRunner _runner = null!;
    private Task? _starting;

    /// <summary>What SessionStart hooks added; sent after the system prompt.</summary>
    public string? Context { get; private set; }

    /// <summary>The hooks that run from now on are those of <paramref name="agent"/>.</summary>
    public void Use(AgentConfig agent) => _runner = new HookRunner(agent, session.Log, () => session.WorkingFolder);

    /// <summary>A sub-agent runs its parent's hooks and keeps the context the parent was given.</summary>
    public void TakeFrom(SessionHooks parent)
    {
        _runner = parent._runner;
        Context = parent.Context;
    }

    public void ForgetContext() => Context = null;

    /// <summary>
    /// Runs the SessionStart hooks (source <c>startup</c>, <c>resume</c> or <c>compact</c>). Their context replaces any
    /// earlier one and is sent after the system prompt from the next call on.
    /// </summary>
    public Task StartAsync(string source, CancellationToken cancellationToken)
    {
        // A run waits for this, so a message sent right after opening sees the hooks' context in either front end.
        var starting = StartCoreAsync(source, cancellationToken);
        _starting = starting.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return starting;
    }

    /// <summary>Waits for the SessionStart hooks under way, whether they end well or not.</summary>
    public async Task StartedAsync(CancellationToken cancellationToken)
    {
        if (_starting is { } starting)
        {
            await starting.WaitAsync(cancellationToken);
        }
    }

    /// <summary>The Stop hooks at the end of a turn. What they want the model told to carry on with, or null when the turn may end.</summary>
    public async Task<string?> StopAsync(Message reply, bool active, CancellationToken cancellationToken)
    {
        if (!_runner.Has("Stop"))
        {
            return null;
        }

        var input = ContextInput("Stop");
        input["last_assistant_message"] = reply.Text;
        input["stop_hook_active"] = active;
        input["finish_reason"] = reply.Finish;
        var outcome = await _runner.RunAsync("Stop", input, null, cancellationToken);
        return outcome.Block ? outcome.Reason : null;
    }

    /// <summary>The PreToolUse hooks. The refusal they answer with, or null when the call may run.</summary>
    public async Task<ToolResult?> BeforeToolAsync(ToolCallPart call, CancellationToken cancellationToken)
    {
        if (!_runner.Has("PreToolUse"))
        {
            return null;
        }

        var outcome = await _runner.RunAsync("PreToolUse", ToolInput("PreToolUse", call), call.Tool, cancellationToken);
        return outcome.Block ? ToolResult.Deny(outcome.Reason!) : null;
    }

    /// <summary>The PostToolUse hooks (PostToolUseFailure for a failed call). The result with what they added to it.</summary>
    public async Task<ToolResult> AfterToolAsync(ToolCallPart call, ToolResult result, CancellationToken cancellationToken)
    {
        if (result.Denied)
        {
            return result;
        }

        string hookEvent = result.IsError ? "PostToolUseFailure" : "PostToolUse";
        if (!_runner.Has(hookEvent))
        {
            return result;
        }

        var input = ToolInput(hookEvent, call);
        if (result.IsError)
        {
            input["error"] = result.Output;
        }
        else
        {
            input["tool_response"] = new JsonObject { ["llmContent"] = new JsonArray(new JsonObject { ["text"] = result.Output }) };
        }

        var outcome = await _runner.RunAsync(hookEvent, input, call.Tool, cancellationToken);
        if (outcome.AdditionalContext is not { } context)
        {
            return result;
        }

        call.HookChanged = true;
        return result with { Output = $"{result.Output}\n\n{context}" };
    }

    /// <summary>The PreCompact hooks. The instructions for the summary they answer with, or null when they have none.</summary>
    public async Task<string?> BeforeCompactAsync(string trigger, CancellationToken cancellationToken)
    {
        if (!_runner.Has("PreCompact"))
        {
            return null;
        }

        var input = ContextInput("PreCompact");
        input["trigger"] = trigger;
        return (await _runner.RunAsync("PreCompact", input, null, cancellationToken)).AdditionalContext;
    }

    public async Task AfterCompactAsync(string trigger, string summary, CancellationToken cancellationToken)
    {
        if (!_runner.Has("PostCompact"))
        {
            return;
        }

        var input = ContextInput("PostCompact");
        input["trigger"] = trigger;
        input["compact_summary"] = summary;
        await _runner.RunAsync("PostCompact", input, null, cancellationToken);
    }

    private async Task StartCoreAsync(string source, CancellationToken cancellationToken)
    {
        if (!_runner.Has("SessionStart"))
        {
            return;
        }

        var input = Input("SessionStart");
        input["source"] = source;
        var outcome = await _runner.RunAsync("SessionStart", input, null, cancellationToken);
        Context = outcome.AdditionalContext;
        if (Context is not null)
        {
            session.Log.Write($"SessionStart ({source}) added {Context.Length} chars of context");
        }
    }

    /// <summary>The fields every hook gets.</summary>
    private JsonObject Input(string hookEvent) => new()
    {
        ["session_id"] = session.Id,
        ["cwd"] = session.WorkingFolder,
        ["hook_event_name"] = hookEvent,
        ["timestamp"] = Timestamps.Utc(DateTimeOffset.UtcNow),
        ["agent"] = session.Agent.Name,
        ["model"] = session.Model.Name,
    };

    /// <summary>The fields every hook gets, plus where the context stands: <c>context_tokens</c>, <c>context_window</c> (null when unknown) and <c>max_output_tokens</c>.</summary>
    private JsonObject ContextInput(string hookEvent)
    {
        var input = Input(hookEvent);
        input["context_tokens"] = session.ContextEstimate;
        input["context_window"] = session.ContextWindow;
        input["max_output_tokens"] = session.ModelConfig.NoOutputLimit ? null : session.ModelConfig.MaxOutputTokens;
        return input;
    }

    private JsonObject ToolInput(string hookEvent, ToolCallPart call)
    {
        var input = Input(hookEvent);
        input["tool_name"] = call.Tool;
        input["tool_input"] = call.Input.ValueKind == JsonValueKind.Undefined ? new JsonObject() : JsonNode.Parse(call.Input.GetRawText());
        input["tool_use_id"] = call.CallId;
        return input;
    }
}
