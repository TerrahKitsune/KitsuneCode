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
static class SessionWiring
{
    public static SessionServices Services(LoadedConfig config, ISessionStore store, HttpClient http, IPermissionPrompt prompt, IElicitationHandler elicitation, bool generateTitles = false, IQuestionAsker? questions = null, PendingInput? pending = null, bool remoteAnswersOnly = false)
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
        return Build(config, store, http, prompt, elicitation, generateTitles, webClient, searchProvider, questions);
    }

    static SessionServices Build(LoadedConfig config, ISessionStore store, HttpClient http, IPermissionPrompt prompt, IElicitationHandler elicitation, bool generateTitles, HttpClient webClient, ISearchProvider? searchProvider, IQuestionAsker? questions) => new()
    {
        Config = config,
        GenerateTitles = generateTitles && config.App.Titles == TitleMode.Generated,
        Elicitation = elicitation,
        Store = store,
        Providers = new ProviderFactory(config.App, http),
        ChildLauncher = new KcChildLauncher(),
        Tools = (profile, session) =>
        {
            var shell = BuiltInTools.ResolveShell(profile.Config, config.App, ShellDetector.Detect);
            List<ITool> builtIn = [.. BuiltInTools.Create(profile.Config, shell, session.FilesRead, webClient, searchProvider, questions)];
            if (profile.Config.Skills.Count > 0) builtIn.Add(new SkillTool(profile.Skills));
            // A session that runs as a child is not given the session tools: one level only.
            if (session.Children is { } children && session.ParentSessionId is null)
                builtIn.AddRange(SessionTools.Create(children, profile.Config, prompt, session.Permissions, config, name =>
                    name == session.Model.Name
                        ? (session.ContextWindow, session.VisionSource is "server" or "Anthropic" ? session.Vision : null)
                        : (null, null)));
            return new GatedToolBox(profile.Config, () => builtIn.Concat(session.Mcp.Tools), session.Permissions, prompt,
                ct => session.Mcp.EnsureConnectedAsync(profile.Config, session.Notify, ct), profile.Skills.Folders);
        },
    };
}
