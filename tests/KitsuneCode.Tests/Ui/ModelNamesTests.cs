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
        Assert.Equal(
            [
                "a/m    ctx ?  out 32,768  images ?",
                "a-b/m  ctx ?  out 32,768  images ?",
                "b/x    ctx ?  out 32,768  images ?   x-long-id",
                "b/z    ctx ?  out 32,768  images ?",
            ],
            ChatWindow.ModelRows(app, order));
    }

    [Fact]
    public void A_picker_row_shows_the_context_window_the_output_limit_and_whether_the_model_takes_images()
    {
        using var dir = new TempDir();
        dir.File("providers/a.json", """{ "connection": { "type": "anthropic", "baseUrl": "http://a" }, "models": { "big": { "id": "big", "contextWindow": 1048576, "maxOutputTokens": 393216 } } }""");
        dir.File("providers/o.json", """{ "connection": { "type": "openai", "baseUrl": "http://o/v1" }, "models": { "blind": { "id": "blind", "contextWindow": 65536, "vision": false }, "local": { "id": "local" }, "other": { "id": "other" } } }""");
        var app = ConfigLoader.Load(new KitsunePaths(dir.Path)).App;

        var rows = ChatWindow.ModelRows(app, ChatWindow.PickerOrder(app), name => name == "o/local" ? (229376, true) : (null, null));

        Assert.Equal(
            [
                "a/big    ctx 1,048,576  out 393,216  images",
                "o/blind  ctx    65,536  out  32,768  no images",
                "o/local  ctx   229,376  out  32,768  images",
                "o/other  ctx         ?  out  32,768  images ?",
            ],
            rows);
    }

    [Fact]
    public void A_single_providers_row_is_its_loaded_model_with_what_the_server_reported_or_offline()
    {
        using var dir = new TempDir();
        dir.File("providers/llama.json", """{ "connection": { "type": "single", "baseUrl": "http://l/v1" } }""");
        dir.File("providers/gone.json", """{ "connection": { "type": "single", "baseUrl": "http://g/v1" } }""");
        dir.File("providers/o.json", """{ "connection": { "type": "openai", "baseUrl": "http://o/v1" }, "models": { "m": { "id": "m", "contextWindow": 4096 } } }""");
        var app = ConfigLoader.Load(new KitsunePaths(dir.Path)).App;
        app.ServerModels["llama"] = KitsuneCode.Core.Providers.SingleModel.From(
            "llama",
            "C:/m/qwen3.8.gguf",
            new KitsuneCode.Core.Providers.LoadedModelInfo("qwen3.8", true, 131072));

        var order = ChatWindow.PickerOrder(app);

        Assert.Equal(["gone/(offline)", "llama/qwen3.8", "o/m"], order);
        Assert.Equal(
            [
                "gone/(offline)  not answering",
                "llama/qwen3.8   ctx 131,072  out   none  images",
                "o/m             ctx   4,096  out 32,768  images ?",
            ],
            ChatWindow.ModelRows(app, order));
    }

    [Fact]
    public async Task Kc_sessions_writes_the_agent_and_the_full_model_name_joined_by_a_dot_as_utf8_even_when_captured()
    {
        using var h = new SessionHarness();
        h.Provider.Text("ok");
        using (var session = h.NewSession())
        {
            await session.RunAsync("hello", TestContext.Current.CancellationToken);
        }

        var listed = await KcProcess.RunWithErrorsAsync(h.Dir, h.Paths.Root, "sessions", "--all");

        Assert.Equal(0, listed.Exit);
        Assert.Contains("build · llama/local", listed.Output);
        Assert.DoesNotContain('\uFFFD', listed.Output);
    }

    [Fact]
    public void Kc_status_and_the_live_list_and_the_session_dialog_row_join_agent_and_model_by_a_dot()
    {
        var text = new StringWriter();
        KitsuneCode.Cli.Commands.ControlCommands.PrintStatus(text, Status());
        Assert.Contains("agent:    build · llama/local (low)", text.ToString());

        Assert.Contains("build · llama/local", KitsuneCode.Cli.Commands.ControlCommands.LiveRow(Status(), string.Empty));

        var info = new KitsuneCode.Core.Storage.SessionInfo { Id = "ses_1", Folder = "C:/work", Title = "t", LastAgent = "build", LastModel = "llama/local" };
        Assert.Contains("build · llama/local", ChatWindow.SessionRow(info, string.Empty));
    }

    private static KitsuneCode.Core.Control.SessionStatus Status() =>
        new("ses_1", "C:/work", "a title", "build", "llama/local", "low", true, 42, "idle", 1000, 131072, 3, 0, null, 0, DateTimeOffset.UtcNow);
}
