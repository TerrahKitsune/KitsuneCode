using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Sessions;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Tools.Sessions;

/// <summary>
/// The session tools: start other sessions (<c>kc run --cli-interactive</c> children), see them, read them, send to them, wait
/// for them, answer what they ask and stop them. Each calls the same <see cref="SessionControl"/> function as the CLI, and
/// reaches only the caller's own children. A session that runs as a child is not given them.
/// </summary>
public static class SessionTools
{
    /// <summary>The start of every session tool's name.</summary>
    public const string NamePrefix = "session_";

    /// <summary>The session tools of a coordinator.</summary>
    /// <param name="children">The caller's child sessions, the only ones the tools reach.</param>
    /// <param name="agent">The coordinator's agent, for its <c>childPermissions</c>.</param>
    /// <param name="prompt">Asks the coordinator's user when <c>childPermissions</c> says ask.</param>
    /// <param name="permissions">The coordinator's permissions, holding what Always allow has granted its children.</param>
    /// <param name="config">What <c>session_start</c> offers and checks: the agents, the models, their effort levels and the defaults.</param>
    /// <param name="ownModel">The caller's own model: what a child runs on unless another is asked for.</param>
    /// <param name="ownEffort">The caller's current effort, given to a child on the caller's own model.</param>
    /// <param name="detected">What kc has already found out about a model beyond its config (context window, vision), or nulls; it makes no server call.</param>
    public static IReadOnlyList<ITool> Create(
        ChildSessions children,
        AgentConfig agent,
        IPermissionPrompt prompt,
        SessionPermissions permissions,
        LoadedConfig config,
        string ownModel,
        Func<string?> ownEffort,
        Func<string, (int? Context, bool? Vision, IReadOnlyList<string>? Levels)>? detected = null) =>
    [
        new StartTool(children, config, DelegateModels(agent, ownModel, config).Allowed, ownModel, ownEffort, detected ?? (_ => (null, null, null))),
        new ListTool(children), new ReadTool(children), new SendTool(children),
        new WaitTool(children), new AnswerTool(children, agent, prompt, permissions), new StopTool(children),
    ];

    /// <summary>The models delegated work may use: the caller's own, then the agent's <c>delegateModels</c> that exist and are enabled. <c>Gone</c> are those that don't.</summary>
    internal static (string[] Allowed, List<string> Gone) DelegateModels(AgentConfig agent, string ownModel, LoadedConfig config)
    {
        var wanted = agent.DelegateModels.Where(m => !config.App.SameModel(m, ownModel)).Distinct().ToList();
        var gone = wanted.Where(m => !config.App.IsAvailable(m)).ToList();
        return ([ownModel, .. wanted.Except(gone).Select(config.App.CurrentName).Distinct()], gone);
    }

    /// <summary>One line naming what a child is waiting for, as <c>session_wait</c> and <c>session_list</c> show it.</summary>
    internal static string PendingLine(PendingInfo p) => $"  {p.Id} ({p.Kind}): {PendingText(p)}";

    /// <summary>One line per model: its name, provider, context window, images and effort levels, as the models appear in a tool's description.</summary>
    internal static string ModelLines(LoadedConfig config, IEnumerable<string> names, Func<string, (int? Context, bool? Vision, IReadOnlyList<string>? Levels)> detected)
    {
        var text = new StringBuilder();
        foreach (var name in names.OrderBy(n => n, StringComparer.Ordinal))
        {
            var model = config.Model(name);
            var (context, vision, detectedLevels) = detected(name);
            var facts = new List<string> { $"provider {model.Provider}" };
            if (!string.IsNullOrWhiteSpace(model.Name))
            {
                facts.Insert(0, model.Name);
            }

            if ((model.ContextWindow ?? context) is { } window)
            {
                facts.Add($"context {window}");
            }

            if ((model.Vision ?? vision) is { } sees)
            {
                facts.Add(sees ? "sees images" : "no images");
            }

            facts.Add((model.ReasoningLevels?.Names ?? detectedLevels) is { } levels
                ? $"efforts {string.Join(", ", levels)}{(model.ReasoningEffort is { } e ? $" (default {e})" : string.Empty)}"
                : "no effort levels");
            text.Append("- ").Append(name).Append(": ").Append(string.Join("; ", facts)).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>What a pending request asks, without its id.</summary>
    internal static string PendingText(PendingInfo p) => p.Kind switch
    {
        PendingInfo.Permission => (string?)p.Details["reason"] ?? (string?)p.Details["tool"] ?? "a permission",
        PendingInfo.Elicitation => $"{(string?)p.Details["server"]}: {(string?)p.Details["message"]}",
        _ => string.Join(" | ", (p.Details["questions"] as JsonArray ?? []).Select(q => (string?)q?["question"])),
    };

    private static string Brief(string? text, int max = 2000)
    {
        text ??= string.Empty;
        return text.Length <= max ? text : text[..max] + "…";
    }

    private abstract class Tool(ChildSessions children, string name, string description, string schema) : ITool
    {
        public string Name => name;
        public string Description => description;
        public JsonElement Parameters { get; } = ToolArgs.Schema(schema);
        protected ChildSessions Children => children;

        public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
        {
            try
            {
                return await RunAsync(input, cancellationToken);
            }
            catch (Exception e) when (e is SessionException or ToolArgumentException)
            {
                return ToolResult.Error(e.Message);
            }
        }

        protected abstract Task<ToolResult> RunAsync(JsonElement input, CancellationToken cancellationToken);
    }

    private sealed class StartTool(
        ChildSessions children,
        LoadedConfig config,
        string[] allowed,
        string ownModel,
        Func<string?> ownEffort,
        Func<string, (int? Context, bool? Vision, IReadOnlyList<string>? Levels)> detected) : Tool(
            children,
            NamePrefix + "start",
            "Start a new session as your child and give it its first message. Returns at once with the session's id; use session_wait to wait for it. " +
            "The child is a separate session in the same folder with its own context, agent and tools; its messages from you arrive as user messages. " +
            "Its questions and permission requests come back to you (session_wait shows them; session_answer answers them).\n\n" +
            "Leave model and effort out unless the user asked for a specific model; the default is your own model (" + ownModel + ") at your current effort.\n\n" +
            Choices(config, allowed, detected),
            """
        {
          "type": "object",
          "properties": {
            "prompt": { "type": "string", "description": "The child's first message: the task, with everything it needs to know" },
            "agent": { "type": "string", "description": "The child's agent (default: the configured default)" },
            "model": { "type": "string", "description": "The child's model, one of those listed. Leave it out unless the user asked for a specific model: the default is your own" },
            "effort": { "type": "string", "description": "The child's reasoning effort, one of its model's reasoningLevels. Leave it out unless the user asked for one: the default is your current effort, on your own model" },
            "title": { "type": "string", "description": "A short title for the child, shown in listings" }
          },
          "required": ["prompt"]
        }
        """)
    {
        /// <summary>The agents and models a child can be given, with their facts, and the defaults: the tail of the tool's description.</summary>
        internal static string Choices(LoadedConfig config, string[] allowed, Func<string, (int? Context, bool? Vision, IReadOnlyList<string>? Levels)> detected)
        {
            var text = new StringBuilder("Agents (default: " + config.App.Defaults.Agent + "):\n");
            foreach (var (name, agent) in config.Agents.OrderBy(a => a.Key, StringComparer.Ordinal))
                text.Append("- ").Append(name).Append(agent.Description is { Length: > 0 } d ? ": " + d : string.Empty).Append('\n');
            text.Append("\nModels:\n").Append(ModelLines(config, allowed, detected));
            return text.ToString().TrimEnd();
        }

        protected override async Task<ToolResult> RunAsync(JsonElement input, CancellationToken cancellationToken)
        {
            string prompt = ToolArgs.String(input, "prompt");
            if (string.IsNullOrWhiteSpace(prompt))
            {
                throw new ToolArgumentException("The parameter 'prompt' must not be empty.");
            }

            string? agent = ToolArgs.OptionalString(input, "agent"), model = ToolArgs.OptionalString(input, "model");
            string? effort = ToolArgs.OptionalString(input, "effort"), title = ToolArgs.OptionalString(input, "title");
            Validate(agent, model, effort);
            if (string.IsNullOrWhiteSpace(model))
            {
                model = ownModel;
            }

            // Another model starts at its own default effort: the caller's choice may not exist there.
            if (string.IsNullOrWhiteSpace(effort) && config.App.SameModel(model, ownModel))
            {
                effort = ownEffort();
            }

            string id = await Children.StartAsync(agent, model, string.IsNullOrWhiteSpace(title) ? null : title.Trim(), cancellationToken);
            var control = Children.Control;
            try
            {
                // Effort changes between turns, so it is set before the first message starts one.
                if (!string.IsNullOrWhiteSpace(effort))
                {
                    await control.SwitchAsync(id, ControlTarget.SwitchEffort, effort, cancellationToken);
                }

                await control.SendAsync(id, prompt, cancellationToken);
            }
            catch (SessionException e)
            {
                return ToolResult.Error($"Started {id} but could not give it its task: {e.Message} Stop it with session_stop(end) or send it the task with session_send.");
            }
            var status = await control.StatusAsync(id, cancellationToken);
            return new ToolResult($"Started session {id} (agent {status.Agent}, model {status.Model}; scratchpad {Children.ScratchDir(id)}) and sent it the prompt. Use session_wait to wait for it.");
        }

        /// <summary>An agent, model or effort that doesn't exist or isn't offered (or an effort the model doesn't have) is an error that lists what does.</summary>
        private void Validate(string? agent, string? model, string? effort)
        {
            if (agent is { Length: > 0 } && !config.Agents.ContainsKey(agent))
            {
                throw new ToolArgumentException($"No agent named '{agent}'. Agents: {string.Join(", ", config.Agents.Keys.Order(StringComparer.Ordinal))}.");
            }

            if (model is { Length: > 0 } && !allowed.Any(a => config.App.SameModel(a, model)))
            {
                throw new ToolArgumentException($"Model '{model}' is not one this agent may use for a child. Models: {string.Join(", ", allowed)}.{config.App.FullNameHint(model)}");
            }

            if (string.IsNullOrWhiteSpace(effort))
            {
                return;
            }

            string modelName = model is { Length: > 0 } ? model : ownModel;
            var levels = config.Model(modelName).ReasoningLevels?.Names ?? detected(modelName).Levels;
            if (levels is null)
            {
                throw new ToolArgumentException($"Model '{modelName}' has no effort levels, so effort '{effort}' can't be set. Leave effort out.");
            }

            if (!levels.Contains(effort))
            {
                throw new ToolArgumentException($"Model '{modelName}' has no effort '{effort}'. Its efforts: {string.Join(", ", levels)}.");
            }
        }
    }

    private sealed class ListTool(ChildSessions children) : Tool(
        children,
        NamePrefix + "list",
        "List your children: id, title, agent, model, state (running, idle, waiting for input, or ended), context use, and anything they wait for you to answer.",
        """{ "type": "object", "properties": {} }""")
    {
        protected override async Task<ToolResult> RunAsync(JsonElement input, CancellationToken cancellationToken)
        {
            var text = new StringBuilder();
            foreach (var info in Children.List())
            {
                var status = await Children.Control.StatusAsync(info.Id, cancellationToken);
                string state = status.Live ? status.State : "ended";
                string context = status.ContextPercent is { } p ? $", context {p:0}%" : string.Empty;
                text.Append($"{info.Id}  {info.DisplayTitle}  agent {status.Agent}, model {status.Model}, {state}{context}, scratchpad {Children.ScratchDir(info.Id)}\n");
                if (status.Live)
                {
                    foreach (var pending in await Children.Control.PendingAsync(info.Id, cancellationToken))
                    {
                        text.Append(PendingLine(pending)).Append('\n');
                    }
                }
            }
            return new ToolResult(text.Length == 0 ? "You have no children." : text.ToString().TrimEnd());
        }
    }

    private sealed class ReadTool(ChildSessions children) : Tool(
        children,
        NamePrefix + "read",
        "Read a child's transcript as text: its messages and one line per tool call.",
        """
        {
          "type": "object",
          "properties": {
            "id": { "type": "string", "description": "The child's session id" },
            "last": { "type": "integer", "description": "Only the last N messages (default: all)" }
          },
          "required": ["id"]
        }
        """)
    {
        protected override Task<ToolResult> RunAsync(JsonElement input, CancellationToken cancellationToken)
        {
            string id = ToolArgs.String(input, "id");
            Children.Child(id);
            string text = TranscriptText.Render(Children.Control.Read(id, ToolArgs.OptionalInt(input, "last")));
            return Task.FromResult(new ToolResult(text.Length == 0 ? "(no messages yet)" : text));
        }
    }

    private sealed class SendTool(ChildSessions children) : Tool(
        children,
        NamePrefix + "send",
        "Send a message to a child: it steers a turn that is running (it joins at the next step) and starts a turn when the child is idle. " +
        "A child that has ended is started again on its session first. Does not wait for an answer; use session_wait.",
        """
        {
          "type": "object",
          "properties": {
            "id": { "type": "string", "description": "The child's session id" },
            "text": { "type": "string", "description": "The message" }
          },
          "required": ["id", "text"]
        }
        """)
    {
        protected override async Task<ToolResult> RunAsync(JsonElement input, CancellationToken cancellationToken)
        {
            string id = ToolArgs.String(input, "id"), text = ToolArgs.String(input, "text");
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new ToolArgumentException("The parameter 'text' must not be empty.");
            }

            bool wasEnded = !(await Children.Control.StatusAsync(Children.Child(id).Id, cancellationToken)).Live;
            await Children.EnsureRunningAsync(id, cancellationToken);
            string result = await Children.Control.SendAsync(id, text, cancellationToken);
            string how = result == ControlTarget.Queued ? "it joins the turn that is running at the next step" : "it started a turn";
            return new ToolResult($"Sent to {id}: {how}.{(wasEnded ? " The session had ended and was started again." : string.Empty)}");
        }
    }

    private sealed class WaitTool(ChildSessions children) : Tool(
        children,
        NamePrefix + "wait",
        "Wait until one of the listed children stops: its turn ended (you get its final answer) or it waits for input (you get what it asks, with ids for session_answer). " +
        "A child that is idle answers at once with its last answer. Always give a timeout; when it runs out nothing has stopped and you can wait again. " +
        "Wait instead of polling.",
        """
        {
          "type": "object",
          "properties": {
            "ids": { "type": "array", "items": { "type": "string" }, "description": "The children to wait for" },
            "timeout": { "type": "integer", "description": "Seconds to wait at most (1 to 3600)" }
          },
          "required": ["ids", "timeout"]
        }
        """)
    {
        protected override async Task<ToolResult> RunAsync(JsonElement input, CancellationToken cancellationToken)
        {
            var ids = ToolArgs.OptionalStrings(input, "ids");
            if (ids.Count == 0)
            {
                throw new ToolArgumentException("The parameter 'ids' must list at least one child.");
            }

            int seconds = ToolArgs.OptionalInt(input, "timeout") ?? throw new ToolArgumentException("The required parameter 'timeout' is missing.");
            if (seconds is < 1 or > 3600)
            {
                throw new ToolArgumentException("The parameter 'timeout' must be between 1 and 3600 seconds.");
            }

            foreach (var id in ids)
            {
                Children.Child(id);
            }

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var waits = ids.Distinct().ToDictionary(id => id, id => WaitOneAsync(id, TimeSpan.FromSeconds(seconds), stop.Token));
            var first = await Task.WhenAny(waits.Values);
            await stop.CancelAsync();
            string text = await first;
            foreach (var other in waits.Values.Where(w => w != first))
            {
                _ = other.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            }

            return new ToolResult(text);
        }

        private async Task<string> WaitOneAsync(string id, TimeSpan timeout, CancellationToken cancellationToken)
        {
            try
            {
                var outcome = await Children.Control.WaitAsync(id, timeout, cancellationToken);
                return outcome.Outcome switch
                {
                    "finished" => $"{id} finished its turn ({outcome.Done?["finish"]?.GetValue<string>() ?? "stop"}). Its answer:\n{Brief(outcome.Answer)}",
                    "pending" => $"{id} is waiting for input:\n{string.Join("\n", outcome.Pending.Select(PendingLine))}\nAnswer with session_answer.",
                    _ => $"Timed out after {timeout.TotalSeconds:0} s: none of the listed children stopped.",
                };
            }
            catch (SessionNotLiveException)
            {
                return $"{id} has ended. session_send starts it again; session_read shows what it did.";
            }
        }
    }

    private sealed class AnswerTool(ChildSessions children, AgentConfig agent, IPermissionPrompt prompt, SessionPermissions permissions) : Tool(
        children,
        NamePrefix + "answer",
        "Answer something a child waits for (session_wait and session_list show it with an id). " +
        "For a permission request answer allow or deny; for an elicitation decline, cancel, or a JSON object of the form's values to accept; " +
        "for a question one value per line: an option label, other:<text>, or decline. Allowing a permission or accepting an elicitation is checked " +
        "against rules the user set for you: it may go through, be refused, or be put to the user first. Give a reason when you allow.",
        """
        {
          "type": "object",
          "properties": {
            "id": { "type": "string", "description": "The child's session id" },
            "pending": { "type": "string", "description": "The pending id (p1, p2, …)" },
            "answer": { "type": "string", "description": "The answer, as described" },
            "reason": { "type": "string", "description": "Why you allow it; shown to the user if they are asked" }
          },
          "required": ["id", "pending", "answer"]
        }
        """)
    {
        protected override async Task<ToolResult> RunAsync(JsonElement input, CancellationToken cancellationToken)
        {
            string id = ToolArgs.String(input, "id"), pendingId = ToolArgs.String(input, "pending"), text = ToolArgs.String(input, "answer");
            string? reason = ToolArgs.OptionalString(input, "reason");
            var info = Children.Child(id);
            var control = Children.Control;
            var pending = (await control.PendingAsync(id, cancellationToken)).FirstOrDefault(p => p.Id == pendingId)
                ?? throw new SessionException($"{id} has no pending input {pendingId} (it may have been answered already).");

            var answer = pending.Kind switch
            {
                PendingInfo.Permission => PermissionAnswerOf(text),
                PendingInfo.Elicitation => PendingAnswers.Elicitation(text),
                _ => PendingAnswers.Question(text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
            };

            string? refusal = null;
            if (IsApproval(pending.Kind, answer))
            {
                switch (await new ChildAnswerGate(agent, prompt, permissions).CheckAsync(id, info.LastAgent, pending, reason, cancellationToken))
                {
                    case ChildAnswerGate.Verdict.Refused:
                        return ToolResult.Deny($"Not sent: your childPermissions rules do not allow approving this ({PendingLine(pending).Trim()}). The child is still waiting; deny it, or tell the user.");
                    case ChildAnswerGate.Verdict.UserDenied:
                        answer = PendingAnswers.Permission("deny");
                        if (pending.Kind == PendingInfo.Elicitation)
                        {
                            answer = PendingAnswers.Elicitation("decline");
                        }

                        refusal = "The user did not allow it, so the child was told no.";
                        break;
                }
            }

            await control.AnswerAsync(id, pendingId, answer, cancellationToken);
            return new ToolResult(refusal ?? $"Answered {pendingId} of {id}.");
        }

        private static JsonObject PermissionAnswerOf(string text) => text.Trim().ToLowerInvariant() switch
        {
            "allow" => PendingAnswers.Permission("allow"),
            "deny" => PendingAnswers.Permission("deny"),
            _ => throw new SessionException("A permission request is answered with allow or deny."),
        };

        private static bool IsApproval(string kind, JsonObject answer) => kind switch
        {
            PendingInfo.Permission => answer["decision"]?.GetValue<string>() == "allow",
            PendingInfo.Elicitation => answer["action"]?.GetValue<string>() == "accept",
            _ => false,
        };
    }

    private sealed class StopTool(ChildSessions children) : Tool(
        children,
        NamePrefix + "stop",
        "Stop a child's turn (like pressing Esc twice), or with end=true close the child's session process. An ended child can be started again with session_send.",
        """
        {
          "type": "object",
          "properties": {
            "id": { "type": "string", "description": "The child's session id" },
            "end": { "type": "boolean", "description": "Close the child instead of only stopping its turn" }
          },
          "required": ["id"]
        }
        """)
    {
        protected override async Task<ToolResult> RunAsync(JsonElement input, CancellationToken cancellationToken)
        {
            string id = ToolArgs.String(input, "id");
            Children.Child(id);
            var control = Children.Control;
            var status = await control.StatusAsync(id, cancellationToken);
            if (!status.Live)
            {
                return new ToolResult($"{id} has already ended.");
            }

            if (ToolArgs.OptionalBool(input, "end"))
            {
                await control.EndAsync(id, cancellationToken);
                return new ToolResult($"Ended {id}. session_send starts it again.");
            }
            string result = await control.CancelAsync(id, cancellationToken);
            return new ToolResult(result == ControlTarget.Cancelled ? $"Stopped the turn of {id}." : $"{id} had no turn running.");
        }
    }
}
