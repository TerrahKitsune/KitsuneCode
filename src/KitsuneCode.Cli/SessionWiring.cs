using KitsuneCode.Cli.Headless;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Skills;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using KitsuneCode.Core.Tools.Sessions;
using KitsuneCode.Core.Tools.Web;

namespace KitsuneCode.Cli;

/// <summary>Builds the services a session runs on, the same for the full-screen view and headless mode.</summary>
internal static class SessionWiring
{
    public static SessionServices Services(LoadedConfig config, ISessionStore store, HttpClient http, IPermissionPrompt prompt, IElicitationHandler elicitation, bool generateTitles = false, IQuestionAsker? questions = null, PendingInput? pending = null, bool remoteAnswersOnly = false, IMcpSignIn? signIn = null, bool runsScheduledTurns = false)
    {
        if (pending is not null)
        {
            // With no window (kc run --cli-interactive) the only way to answer is kc answer, and the question tool is offered.
            prompt = pending.WrapPermission(remoteAnswersOnly ? null : prompt);
            elicitation = pending.WrapElicitation(remoteAnswersOnly ? null : elicitation);
            questions = remoteAnswersOnly || questions is not null ? pending.WrapQuestions(remoteAnswersOnly ? null : questions) : null;
        }
        var webClient = WebFetchTool.CreateHttpClient();
        ISearchProvider? searchProvider = config.App.Search is { ApiKey: { } key } ? new TavilySearchProvider(key, webClient) : null;
        return Build(config, store, http, prompt, elicitation, generateTitles, webClient, searchProvider, questions, signIn, runsScheduledTurns);
    }

    private static SessionServices Build(LoadedConfig config, ISessionStore store, HttpClient http, IPermissionPrompt prompt, IElicitationHandler elicitation, bool generateTitles, HttpClient webClient, ISearchProvider? searchProvider, IQuestionAsker? questions, IMcpSignIn? signIn, bool runsScheduledTurns)
    {
        SessionServices services = null!;
        services = new()
    {
        Config = config,
        GenerateTitles = generateTitles && config.App.Titles == TitleMode.Generated,
        Elicitation = elicitation,
        McpSignIn = signIn,
        RunsScheduledTurns = runsScheduledTurns,
        Store = store,
        Providers = new ProviderFactory(() => services.Config.App, http),
        ChildLauncher = new KcChildLauncher(),
        Tools = (profile, session) =>
        {
            var shell = BuiltInTools.ResolveShell(profile.Config, services.Config.App, ShellDetector.Detect);

            // A sub-agent can't ask anyone: it has no question tool, and what its rules would ask about is declined.
            var asker = session.IsSubAgent ? null : questions;
            IPermissionPrompt asks = session.IsSubAgent ? new DenyingPermissionPrompt() : prompt;
            List<ITool> builtIn = [.. BuiltInTools.Create(profile.Config, shell, session.FilesRead, webClient, searchProvider, asker)];
            if (profile.Config.Skills.Count > 0)
            {
                builtIn.Add(new SkillTool(profile.Skills));
            }

            // A reviewer changes nothing, so it gets no file-changing tools; it keeps the shell
            // and MCP tools because checking the work needs them.
            if (session.IsReview)
            {
                builtIn.RemoveAll(t => t is WriteTool or EditTool);
                builtIn.Add(new ReviewReadTool(session));
                builtIn.Add(new ReviewAnswerTool(session));
            }

            (int? Context, bool? Vision, IReadOnlyList<string>? Levels) Detected(string name) => name == session.Model.Name
                ? (session.ContextWindow, session.VisionSource is "server" or "Anthropic" ? session.Vision : null, session.ServerReasoningLevels)
                : (null, null, null);

            // A session that runs as a child is not given the session tools: one level only.
            if (session.Children is { } children && session.ParentSessionId is null)
            {
                builtIn.AddRange(SessionTools.Create(children, profile.Config, prompt, session.Permissions, services.Config, session.Model.Name, () => session.ReasoningEffort, Detected));
            }

            // Neither a sub-agent (a reviewer is one) nor a child session is given the subagent and review tools.
            if (!session.IsSubAgent && session.ParentSessionId is null)
            {
                builtIn.Add(new SubAgentTool(session, services.Config, Detected));
                builtIn.Add(new ReviewTool(session));
            }

            // Only where a scheduled turn can fire; like review, an agent has it only when its tools list it.
            if (session.CanSchedule)
            {
                builtIn.Add(new WakeUpTool(session));
            }

            return new GatedToolBox(
                profile.Config,
                () => builtIn.Concat(session.Mcp.Tools),
                session.Permissions,
                asks,
                ct => session.Mcp.EnsureConnectedAsync(profile.Config, session.Notify, ct),
                profile.Skills.Folders,
                session.IsChildScratchpad,
                session.Notify);
        },
    };
        return services;
    }
}
