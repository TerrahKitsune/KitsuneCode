using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Tools;

/// <summary>The built-in tools, built for one agent.</summary>
public static class BuiltInTools
{
    /// <summary>The built-in tools a command may wrap, with their parameters: the ones every agent has, and <c>webfetch</c>.</summary>
    public static IReadOnlyDictionary<string, System.Text.Json.JsonElement> Wrappable { get; } =
        Create(new AgentConfig(), new ShellConfig(), new FileReadTracker(), new HttpClient()).ToDictionary(t => t.Name, t => t.Parameters);

    /// <summary>The built-in tools an agent has.</summary>
    /// <param name="agent">The agent, for its output limits and the environment variables <c>bash</c> leaves out.</param>
    /// <param name="shell">How <c>bash</c> runs commands.</param>
    /// <param name="tracker">Which files the session has read, so a write can't overwrite what it hasn't seen.</param>
    /// <param name="web">The client <c>webfetch</c> uses; without it the tool isn't created.</param>
    /// <param name="search">The configured search provider; without one <c>websearch</c> isn't created.</param>
    /// <param name="questions">Asks the user; without it (headless runs) <c>question</c> isn't created.</param>
    public static IReadOnlyList<ITool> Create(AgentConfig agent, ShellConfig shell, FileReadTracker tracker, HttpClient? web = null, Web.ISearchProvider? search = null, IQuestionAsker? questions = null)
    {
        List<ITool> tools =
        [
            new ReadTool(tracker, agent.Output.MaxBytes),
            new WriteTool(tracker),
            new EditTool(tracker),
            new ListTool(),
            new GlobTool(),
            new GrepTool(),
            new BashTool(shell, agent.EnvRemove, agent.Output),
        ];
        if (web is not null)
        {
            tools.Add(new Web.WebFetchTool(web));
        }

        if (search is not null)
        {
            tools.Add(new Web.WebSearchTool(search));
        }

        if (questions is not null)
        {
            tools.Add(new QuestionTool(questions));
        }

        return tools;
    }

    /// <summary>Whether a tool of this name exists, or may exist for some agent: a command cannot take it.</summary>
    public static bool IsToolName(string name) =>
        Wrappable.ContainsKey(name) || name is Web.WebSearchTool.ToolName or QuestionTool.ToolName or Skills.SkillTool.ToolName or SubAgentTool.ToolName or ReviewTool.ToolName or WakeUpTool.ToolName
        || name.StartsWith(Sessions.SessionTools.NamePrefix, StringComparison.Ordinal) || name.StartsWith(Mcp.McpServers.ToolPrefix, StringComparison.Ordinal);

    /// <summary>The agent's shell: its own <c>shell</c> setting over <c>config.json</c>'s, filling a missing path.</summary>
    public static ShellConfig ResolveShell(AgentConfig agent, AppConfig app, Func<ShellConfig> detect)
    {
        var configured = app.Shell ?? detect();
        if (agent.Shell is not { } own)
        {
            return configured;
        }

        if (own.Path is not null)
        {
            return own;
        }

        if (own.Kind == configured.Kind && configured.Path is not null)
        {
            return new ShellConfig { Kind = own.Kind, Path = configured.Path };
        }

        if (own.Kind == ShellKind.PowerShell)
        {
            return new ShellConfig { Kind = ShellKind.PowerShell, Path = Setup.ShellDetector.PowerShellPath };
        }

        var detected = detect();
        return detected.Kind == ShellKind.Bash ? detected : throw new ConfigException(agent.Name, "shell", "kind is bash but Git Bash was not found");
    }
}
