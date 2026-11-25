using KitsuneCode.Cli.Ui;
using KitsuneCode.Core.Config;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Ui;

/// <summary>How a model's name, <c>provider/key</c>, is listed and shown.</summary>
public class ModelNamesTests
{
    [Fact]
    public void The_picker_lists_models_by_provider_then_key_each_as_its_full_name_with_the_id_only_when_it_differs()
    {
        using var dir = new TempDir();
        dir.File("providers/b.json", """{ "connection": { "type": "openai", "baseUrl": "http://b/v1" }, "models": { "z": { "id": "z" }, "x": { "id": "x-long-id" } } }""");
        dir.File("providers/a-b.json", """{ "connection": { "type": "openai", "baseUrl": "http://ab/v1" }, "models": { "m": { "id": "m" } } }""");
        dir.File("providers/a.json", """{ "connection": { "type": "openai", "baseUrl": "http://a/v1" }, "models": { "m": { "id": "m" }, "off": { "id": "off", "disabled": true } } }""");
        var app = ConfigLoader.Load(new KitsunePaths(dir.Path)).App;

        var order = ChatWindow.PickerOrder(app);

        Assert.Equal(["a/m", "a-b/m", "b/x", "b/z"], order);
        Assert.Equal(["a/m", "a-b/m", "b/x    x-long-id", "b/z"], ChatWindow.ModelRows(app, order).Select(r => r.TrimEnd()));
    }

    [Fact]
    public async Task Kc_sessions_and_status_show_the_agent_and_the_full_model_name_joined_by_a_dot()
    {
        using var h = new SessionHarness();
        h.Provider.Text("ok");
        using (var session = h.NewSession())
        {
            await session.RunAsync("hello", TestContext.Current.CancellationToken);
        }

        var listed = await KcProcess.RunWithErrorsAsync(h.Dir, h.Paths.Root, "sessions", "--all");

        Assert.Equal(0, listed.Exit);
        Assert.True(System.Text.RegularExpressions.Regex.IsMatch(listed.Output, @"build \S llama/local"), listed.Output); // the dot, whatever the console makes of it
        Assert.DoesNotContain("build/llama", listed.Output);
    }
}
