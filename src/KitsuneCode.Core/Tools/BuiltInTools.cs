using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Tools;

/// <summary>The built-in tools, built for one agent.</summary>
public static class BuiltInTools
{
    public static readonly string[] Names = ["read", "write", "edit", "list", "glob", "grep", "bash", "webfetch", "websearch", "question"];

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
        if (web is not null) tools.Add(new Web.WebFetchTool(web));
        if (search is not null) tools.Add(new Web.WebSearchTool(search));
        if (questions is not null) tools.Add(new QuestionTool(questions));
        return tools;
    }

    /// <summary>The agent's shell: its own <c>shell</c> setting over <c>config.json</c>'s, filling a missing path.</summary>
    public static ShellConfig ResolveShell(AgentConfig agent, AppConfig app, Func<ShellConfig> detect)
    {
        var configured = app.Shell ?? detect();
        if (agent.Shell is not { } own) return configured;
        if (own.Path is not null) return own;
        if (own.Kind == configured.Kind && configured.Path is not null) return new ShellConfig { Kind = own.Kind, Path = configured.Path };
        if (own.Kind == ShellKind.PowerShell) return new ShellConfig { Kind = ShellKind.PowerShell, Path = Setup.ShellDetector.PowerShellPath };
        var detected = detect();
        return detected.Kind == ShellKind.Bash ? detected : throw new ConfigException(agent.Name, "shell", "kind is bash but Git Bash was not found");
    }
}
