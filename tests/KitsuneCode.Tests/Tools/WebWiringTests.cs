using KitsuneCode.Cli;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Tools;

/// <summary>The real composition: <c>SessionWiring</c> builds the sessions both front ends run, so the web tools must come out of it.</summary>
public class WebWiringTests
{
    [Fact]
    public void With_a_search_config_the_first_run_agents_are_offered_both_web_tools()
    {
        using var h = Harness(withSearch: true);

        foreach (string agent in new[] { "build", "plan" })
        {
            var tools = OfferedTools(h, agent);
            Assert.Contains("webfetch", tools);
            Assert.Contains("websearch", tools);
        }
    }

    [Fact]
    public void Without_a_search_config_only_webfetch_is_offered()
    {
        using var h = Harness(withSearch: false);

        var tools = OfferedTools(h, "build");

        Assert.Contains("webfetch", tools);
        Assert.DoesNotContain("websearch", tools);
    }

    private static SessionHarness Harness(bool withSearch) => new(paths =>
    {
        string config = File.ReadAllText(paths.ConfigFile);
        if (withSearch)
        {
            config = config.Replace("\"defaults\":", "\"search\": { \"provider\": \"tavily\", \"apiKey\": \"{env:KC_TEST_WIRING_TAVILY_KEY}\" }, \"defaults\":");
        }

        File.WriteAllText(paths.ConfigFile, config);
    });

    private static string[] OfferedTools(SessionHarness h, string agent)
    {
        var services = SessionWiring.Services(h.Services().Config, h.Store, new HttpClient(), new DenyingPermissionPrompt(), new FixedElicitationAnswer("decline"));
        using var session = AgentSession.Create(services, h.Sink, h.Folder, agent, null);
        return [.. session.OfferedTools.Select(t => t.Name)];
    }
}
