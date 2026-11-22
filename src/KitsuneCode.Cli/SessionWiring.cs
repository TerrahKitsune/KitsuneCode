using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Setup;
using KitsuneCode.Core.Skills;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Cli;

/// <summary>Builds the services a session runs on, the same for the full-screen view and headless mode.</summary>
static class SessionWiring
{
    public static SessionServices Services(LoadedConfig config, ISessionStore store, HttpClient http, IPermissionPrompt prompt, IElicitationHandler elicitation, bool interactive = false) => new()
    {
        Config = config,
        GenerateTitles = interactive && config.App.Titles == TitleMode.Generated,
        Elicitation = elicitation,
        Store = store,
        Providers = new ProviderFactory(config.App, http),
        Tools = (profile, session) =>
        {
            var shell = BuiltInTools.ResolveShell(profile.Config, config.App, ShellDetector.Detect);
            List<ITool> builtIn = [.. BuiltInTools.Create(profile.Config, shell, session.FilesRead)];
            if (profile.Config.Skills.Count > 0) builtIn.Add(new SkillTool(profile.Skills));
            return new GatedToolBox(profile.Config, () => builtIn.Concat(session.Mcp.Tools), session.Permissions, prompt,
                ct => session.Mcp.EnsureConnectedAsync(profile.Config, session.Notify, ct), profile.Skills.Folders);
        },
    };
}
