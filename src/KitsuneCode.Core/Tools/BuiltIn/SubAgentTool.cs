using System.Text;
using System.Text.Json;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools.Sessions;

namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>
/// <c>subagent</c>: runs tasks as sub-agents inside this process and returns each one's answer. The session's agent loop does the work
/// (<see cref="AgentSession.RunSubAgentsAsync"/>); this validates the call and writes the result. Offered to a session only: never to a
/// sub-agent or a child session.
/// </summary>
public sealed class SubAgentTool : ITool
{
    public const string ToolName = "subagent";

    private readonly AgentSession _session;
    private readonly LoadedConfig _config;
    private readonly string[] _allowed;

    /// <param name="session">The session whose agent, model and effort the sub-agents default to.</param>
    /// <param name="config">The models, for the allowed ones and their efforts.</param>
    /// <param name="detected">What kc has found out about a model beyond its config (context window, vision), or nulls.</param>
    public SubAgentTool(AgentSession session, LoadedConfig config, Func<string, (int? Context, bool? Vision, IReadOnlyList<string>? Levels)> detected)
    {
        _session = session;
        _config = config;
        var (allowed, gone) = SessionTools.DelegateModels(session.Agent.Config, session.Model.Name, config);
        if (gone.Count > 0)
        {
            session.Notify($"delegateModels names {string.Join(", ", gone.Select(m => $"'{m}'"))}, which {(gone.Count == 1 ? "is" : "are")} missing or disabled; delegated work can't use {(gone.Count == 1 ? "it" : "them")}.");
        }

        _allowed = allowed;
        Description = $"""
            Runs tasks as sub-agents and returns their answers. Each task is a fresh agent loop with your agent's system prompt, tools (without subagent and question) and permission rules, its own empty context and the same working folder. It can't see this conversation and can't ask anyone, so put everything it needs in the task; a permission your rules don't allow is declined for it. Use it for work whose steps would only fill your context: searching the project, reading many files, checking something, summarising.

            Tasks run in parallel, a few at a time (as many as the model server has slots, else 4; the rest wait their turn), and the call returns when every task has finished, with each task's final answer under its own heading. Their steps, tool calls and time count toward this run's limits.

            Leave model and effort out unless the user asked for a specific model; the default is your own model ({session.Model.Name}) at your current effort.
            Models for the optional model parameter:
            {SessionTools.ModelLines(config, _allowed, detected).TrimEnd()}
            """;
    }

    public string Name => ToolName;

    public string Description { get; }

    public JsonElement Parameters { get; } = ToolArgs.Schema("""
        {
          "type": "object",
          "properties": {
            "tasks": { "type": "array", "minItems": 1, "items": { "type": "string" }, "description": "One prompt per sub-agent: the task, with everything it needs to know and what its answer should contain" },
            "description": { "type": "string", "description": "A few words saying what these tasks do, for the call's title. The sub-agents do not see it" },
            "model": { "type": "string", "description": "The sub-agents' model, one of those listed. Leave it out unless the user asked for a specific model: the default is your own" },
            "effort": { "type": "string", "description": "The sub-agents' reasoning effort, one of the model's efforts. Leave it out unless the user asked for one: the default is your current effort, on your own model" }
          },
          "required": ["tasks"]
        }
        """);

    public async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken cancellationToken)
    {
        var tasks = Tasks(input);
        string model = ToolArgs.OptionalString(input, "model") is { Length: > 0 } named ? named : _session.Model.Name;
        string? effort = ToolArgs.OptionalString(input, "effort") is { Length: > 0 } given ? given : null;
        Validate(model, effort);

        // Another model starts at its own default effort: the caller's choice may not exist there.
        effort ??= _config.App.SameModel(model, _session.Model.Name) ? _session.ReasoningEffort : null;

        var outcomes = await _session.RunSubAgentsAsync(context.CallId, tasks, model, effort, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new ToolResult(Format(outcomes), IsError: outcomes.All(o => o.Problem is not null));
    }

    private static List<string> Tasks(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("tasks", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            throw new ToolArgumentException("The required parameter 'tasks' must be a list of prompts.");
        }

        var tasks = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw new ToolArgumentException("Each task must be a string: the prompt for one sub-agent.");
            }

            if (string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw new ToolArgumentException("A task must not be empty.");
            }

            tasks.Add(item.GetString()!);
        }
        return tasks.Count > 0 ? tasks : throw new ToolArgumentException("The parameter 'tasks' needs at least one task.");
    }

    private static string Format(IReadOnlyList<SubAgentOutcome> outcomes)
    {
        var text = new StringBuilder();
        foreach (var outcome in outcomes.OrderBy(o => o.Task))
        {
            if (text.Length > 0)
            {
                text.Append("\n\n");
            }

            text.Append($"## Task {outcome.Task}\n");
            if (outcome.Problem is { } problem)
            {
                text.Append($"Did not finish: {problem}.\n").Append(outcome.Answer is { Length: > 0 } partial ? $"The last thing it wrote:\n{partial.Trim()}" : "It had written no answer.");
            }
            else
            {
                text.Append(outcome.Answer is { Length: > 0 } answer ? answer.Trim() : "It finished without writing an answer.");
            }
        }
        return text.ToString();
    }

    /// <summary>A model that isn't allowed, or an effort it doesn't have, is an error that lists what is valid.</summary>
    private void Validate(string model, string? effort)
    {
        if (!_allowed.Any(a => _config.App.SameModel(a, model)))
        {
            throw new ToolArgumentException($"Model '{model}' is not one this agent may use for sub-agents. Models: {string.Join(", ", _allowed)}.{_config.App.FullNameHint(model)}");
        }

        if (effort is null)
        {
            return;
        }

        var levels = EffortLevels(model);
        if (levels is null)
        {
            throw new ToolArgumentException($"Model '{model}' has no effort levels, so effort '{effort}' can't be set. Leave effort out.");
        }

        if (!levels.Contains(effort))
        {
            throw new ToolArgumentException($"Model '{model}' has no effort '{effort}'. Its efforts: {string.Join(", ", levels)}.");
        }
    }

    /// <summary>The entry's levels, else those the server reported for the session's own model.</summary>
    private IReadOnlyList<string>? EffortLevels(string model) =>
        _config.App.SameModel(model, _session.Model.Name) ? _session.ReasoningLevelNames : _config.Model(model).ReasoningLevels?.Names;
}
