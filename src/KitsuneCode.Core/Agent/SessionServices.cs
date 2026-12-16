using KitsuneCode.Core.Config;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Core.Agent;

/// <summary>What a session needs from the outside world.</summary>
public sealed class SessionServices
{
    /// <summary>The config as last read; the window replaces it after <c>/providers</c> changes something, and sessions pick the change up the next time they look.</summary>
    public required LoadedConfig Config { get; set; }
    public required ISessionStore Store { get; init; }
    public required IProviderFactory Providers { get; init; }
    public required Func<AgentProfile, AgentSession, ToolBox> Tools { get; init; }
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    public int ProcessId { get; init; } = Environment.ProcessId;

    /// <summary>The clock the session's schedule counts by.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Whether this front end stays alive between turns and fires scheduled turns (the window, <c>kc run --cli-interactive</c>); a session elsewhere cannot schedule.</summary>
    public bool RunsScheduledTurns { get; init; }

    /// <summary>Answers MCP elicitations; headless declines.</summary>
    public IElicitationHandler Elicitation { get; init; } = new FixedElicitationAnswer("decline");

    /// <summary>Opens the browser when an MCP server asks for a sign-in; only the window has one, so headless runs never sign in.</summary>
    public IMcpSignIn? McpSignIn { get; init; }

    /// <summary>Whether this front end may make the title call (config <c>titles: generated</c>); headless never does.</summary>
    public bool GenerateTitles { get; init; }

    /// <summary>Starts child sessions for the session tools; without one the tools are not offered.</summary>
    public Sessions.IChildLauncher? ChildLauncher { get; init; }
}
