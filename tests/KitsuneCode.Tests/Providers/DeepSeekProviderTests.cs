using System.Net;
using System.Text.Json.Nodes;
using KitsuneCode.Cli.Commands;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Providers;
using KitsuneCode.Tests.Agent;

namespace KitsuneCode.Tests.Providers;

/// <summary>The <c>deepseek</c> provider type: a fixed address, the OpenAI format, and the account's balance. Nothing here calls DeepSeek.</summary>
public class DeepSeekProviderTests
{
    /// <summary>A key reference to a variable no test sets: a provider file needs a key, and resolving this one fails before any request.</summary>
    private const string UnsetKey = "{env:KC_T_DEEPSEEK_UNSET}";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // ---- the file
    [Fact]
    public void A_deepseek_provider_loads_without_an_address_and_uses_the_fixed_one()
    {
        using var h = Harness();

        var app = ConfigLoader.Load(h.Paths).App;

        Assert.Equal(ProviderType.DeepSeek, app.Providers["deepseek"].Type);
        Assert.Null(app.Providers["deepseek"].BaseUrl);
        Assert.Equal("https://api.deepseek.com", app.Providers["deepseek"].Address);
        Assert.True(app.IsAvailable("deepseek/flash"));
    }

    [Fact]
    public void A_deepseek_provider_with_a_base_url_does_not_load()
    {
        using var h = Harness("""{ "type": "deepseek", "baseUrl": "https://api.deepseek.com/v1", "apiKey": "{env:X}" }""");

        var e = Assert.Throws<ConfigException>(() => ConfigLoader.Load(h.Paths));

        Assert.Contains("deepseek.json: connection.baseUrl: a deepseek provider has a fixed address (https://api.deepseek.com); remove baseUrl", e.Message);
    }

    [Fact]
    public void Adding_a_deepseek_provider_writes_the_type_and_key_only_and_an_empty_model_table()
    {
        using var h = new SessionHarness();
        var store = new ProviderStore(h.Paths);

        store.AddProvider("ds", ProviderType.DeepSeek, string.Empty, UnsetKey, null);

        Assert.Equal($$$"""{"connection":{"type":"deepseek","apiKey":"{{{UnsetKey}}}"},"models":{}}""",
            JsonNode.Parse(File.ReadAllText(Path.Combine(h.Paths.ProvidersDir, "ds.json")))!.ToJsonString());
        Assert.Contains("fixed address", Assert.Throws<ProviderStoreException>(() => store.AddProvider("a", ProviderType.DeepSeek, "https://x", "{env:X}", null)).Message);
        Assert.Contains("needs an API key", Assert.Throws<ProviderStoreException>(() => store.AddProvider("b", ProviderType.DeepSeek, string.Empty, null, null)).Message);
    }

    // ---- chat, the model list and the environment block
    [Fact]
    public async Task A_chat_request_goes_to_the_fixed_address_with_the_key()
    {
        using var dir = new TempDir();
        var http = new FakeHttp().Sse("data: {\"choices\":[{\"delta\":{\"content\":\"hi\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
        var provider = new OpenAIProvider("deepseek", DeepSeek(dir.Path), http.Client());
        var model = new ModelRef("deepseek/flash", "deepseek", "deepseek-v4-flash");

        await foreach (var _ in provider.StreamAsync(new ChatRequest(model, new ModelConfig { Id = "deepseek-v4-flash" }, "s", [], [], null), Token))
        {
        }

        Assert.Equal("https://api.deepseek.com/chat/completions", http.Requests[0].RequestUri!.ToString());
        Assert.Equal("Bearer sk-test", http.Requests[0].Headers.Authorization!.ToString());
        Assert.Equal("deepseek-v4-flash", (string?)JsonNode.Parse(http.Bodies[0])!["model"]);
    }

    [Fact]
    public async Task The_model_list_is_asked_at_the_fixed_address()
    {
        using var dir = new TempDir();
        var http = new FakeHttp().Respond(HttpStatusCode.OK, """{"data":[{"id":"deepseek-v4-flash","context_window":1048576,"max_output_tokens":393216}]}""");

        var list = await ModelLister.ListAsync(http.Client(), DeepSeek(dir.Path), Token);

        Assert.Equal("https://api.deepseek.com/models", http.Requests[0].RequestUri!.ToString());
        Assert.Equal("Bearer sk-test", http.Requests[0].Headers.Authorization!.ToString());
        Assert.Equal(["deepseek-v4-flash"], list.Ids);
        Assert.Equal(1048576, list.Details!["deepseek-v4-flash"].ContextWindow);
    }

    [Fact]
    public void The_environment_block_names_the_model_by_its_id_on_DeepSeek()
    {
        Assert.Equal("You are deepseek-v4-flash, running on DeepSeek.", EnvironmentBlock.ModelLine(new ModelConfig { Id = "deepseek-v4-flash" }, ProviderType.DeepSeek, null));
    }

    [Fact]
    public async Task A_session_on_a_deepseek_model_asks_no_server_for_a_loaded_model()
    {
        using var h = Harness();
        h.Provider.Text("hi");
        using var session = h.NewSession(model: "deepseek/flash");

        await session.RunAsync("hello", Token);

        Assert.Equal(0, h.Provider.Lookups);
    }

    [Fact]
    public async Task The_reader_reads_the_total_of_each_currency_and_whether_calls_can_be_made()
    {
        using var dir = new TempDir();
        var http = new FakeHttp()
            .Respond(HttpStatusCode.OK, """{"is_available":true,"balance_infos":[{"currency":"USD","total_balance":"8.42","granted_balance":"0.00","topped_up_balance":"8.42"}]}""")
            .Respond(HttpStatusCode.OK, """{"is_available":true,"balance_infos":[{"currency":"CNY","total_balance":"110.00","granted_balance":"10.00","topped_up_balance":"100.00"},{"currency":"USD","total_balance":"8.42","granted_balance":"0.00","topped_up_balance":"8.42"}]}""")
            .Respond(HttpStatusCode.OK, """{"is_available":false,"balance_infos":[{"currency":"USD","total_balance":"0.00","granted_balance":"0.00","topped_up_balance":"0.00"}]}""");
        var reader = Reader(dir, http);

        var one = await reader.ReadAsync(Token);
        var two = await reader.ReadAsync(Token);
        var empty = await reader.ReadAsync(Token);

        Assert.Equal("https://api.deepseek.com/user/balance", http.Requests[0].RequestUri!.ToString());
        Assert.True(one.Available);
        Assert.Equal("balance $8.42", one.Text);
        Assert.Equal("balance ¥110.00, $8.42", two.Text);
        Assert.Equal([new BalanceAmount("CNY", "110.00"), new BalanceAmount("USD", "8.42")], two.Amounts);
        Assert.False(empty.Available);
        Assert.Equal("balance $0.00", empty.Text);
    }

    [Fact]
    public async Task The_reader_can_be_pointed_at_another_address()
    {
        using var dir = new TempDir();
        var http = new FakeHttp().Respond(HttpStatusCode.OK, """{"is_available":true,"balance_infos":[]}""");

        await Reader(dir, http, "http://127.0.0.1:5000/").ReadAsync(Token);

        Assert.Equal("http://127.0.0.1:5000/user/balance", http.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task An_error_or_an_unreadable_answer_is_a_reason_and_no_balance()
    {
        using var dir = new TempDir();
        var http = new FakeHttp()
            .Respond(HttpStatusCode.Unauthorized, """{"error":{"message":"bad key"}}""")
            .Respond(HttpStatusCode.OK, "<html>")
            .Respond(HttpStatusCode.OK, """{"balance_infos":[]}""")
            .Throw(new HttpRequestException("refused"));
        var reader = Reader(dir, http);

        Assert.Equal((null, "deepseek: the balance request failed with HTTP 401"), await AccountReaders.TryReadAsync(reader, Token));
        Assert.Equal((null, "deepseek: the balance answer is not JSON"), await AccountReaders.TryReadAsync(reader, Token));
        Assert.Equal((null, "deepseek: the balance answer has no is_available or balance_infos"), await AccountReaders.TryReadAsync(reader, Token));
        Assert.Equal((null, "deepseek: the balance request failed: refused"), await AccountReaders.TryReadAsync(reader, Token));
    }

    [Fact]
    public async Task A_reader_that_takes_too_long_gives_up()
    {
        using var dir = new TempDir();
        var read = await AccountReaders.TryReadAsync(Reader(dir, new Hanging()), Token, TimeSpan.FromMilliseconds(100));

        Assert.Equal((null, "timed out"), read);
    }

    [Fact]
    public void Only_a_deepseek_provider_has_a_reader()
    {
        using var dir = new TempDir();
        using var http = new HttpClient();
        Assert.IsType<DeepSeekAccount>(AccountReaders.For("d", DeepSeek(dir.Path), http));
        Assert.Null(AccountReaders.For("o", new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "http://x" }, http));
        Assert.Null(AccountReaders.For("a", new ProviderConfig { Type = ProviderType.Anthropic }, http));
        Assert.Null(AccountReaders.For("s", new ProviderConfig { Type = ProviderType.Single, BaseUrl = "http://x" }, http));
    }

    // ---- kc providers
    [Fact]
    public async Task Kc_providers_gives_the_balance_when_it_could_be_read_and_leaves_it_out_when_not()
    {
        using var h = Harness();
        SessionHarness.AddProviderFile(h.Paths, "broke", $$"""{ "connection": { "type": "deepseek", "apiKey": "{{UnsetKey}}" }, "models": {} }""");
        SessionHarness.AddProviderFile(h.Paths, "gone", $$"""{ "connection": { "type": "deepseek", "apiKey": "{{UnsetKey}}" }, "models": {} }""");
        var app = ConfigLoader.Load(h.Paths).App;
        var answers = new Dictionary<string, FakeHttp>
        {
            ["deepseek"] = new FakeHttp().Respond(HttpStatusCode.OK, """{"is_available":true,"balance_infos":[{"currency":"USD","total_balance":"8.42"}]}"""),
            ["broke"] = new FakeHttp().Respond(HttpStatusCode.OK, """{"is_available":false,"balance_infos":[{"currency":"USD","total_balance":"0.00"}]}"""),
            ["gone"] = new FakeHttp().Respond(HttpStatusCode.ServiceUnavailable, string.Empty),
        };
        int readers = 0;

        var balances = await ProviderCommands.ReadBalancesAsync(app, (name, provider) =>
        {
            if (provider.Type != ProviderType.DeepSeek)
            {
                return null;
            }

            readers++;
            return new DeepSeekAccount(name, DeepSeek(h.Dir), new HttpClient(answers[name]));
        });
        var text = new StringWriter();
        ProviderCommands.Print(text, app, balances, json: false);
        var json = new StringWriter();
        ProviderCommands.Print(json, app, balances, json: true);

        Assert.Equal(3, readers);
        Assert.Contains("deepseek  deepseek  https://api.deepseek.com  (deepseek.json)  balance $8.42\n", text.ToString().Replace("\r\n", "\n"));
        Assert.Contains("broke  deepseek  https://api.deepseek.com  (broke.json)  balance $0.00 (not enough for calls)\n", text.ToString().Replace("\r\n", "\n"));
        Assert.Contains("gone  deepseek  https://api.deepseek.com  (gone.json)\n", text.ToString().Replace("\r\n", "\n"));
        Assert.Contains("llama  openai  http://127.0.0.1:1/v1  (llama.json)\n", text.ToString().Replace("\r\n", "\n"));
        var providers = JsonNode.Parse(json.ToString())!["providers"]!.AsArray().ToDictionary(p => (string)p!["name"]!, p => p!.AsObject());
        Assert.Equal("""{"available":true,"amounts":[{"currency":"USD","total":"8.42"}]}""", providers["deepseek"]["balance"]!.ToJsonString());
        Assert.False((bool)providers["broke"]["balance"]!["available"]!);
        Assert.False(providers["gone"].ContainsKey("balance"));
        Assert.False(providers["llama"].ContainsKey("balance"));
        Assert.Equal("https://api.deepseek.com", (string?)providers["deepseek"]["baseUrl"]);
    }

    [Fact]
    public async Task Kc_providers_exits_0_when_a_balance_could_not_be_read()
    {
        using var h = new SessionHarness(paths => SessionHarness.AddProviderFile(
            paths,
            "deepseek",
            $$"""{ "connection": { "type": "deepseek", "apiKey": "{{UnsetKey}}" }, "models": {} }"""));

        var listed = await KcProcess.RunWithErrorsAsync(h.Dir, h.Paths.Root, "providers");

        Assert.Equal(0, listed.Exit);
        Assert.Contains("deepseek  deepseek  https://api.deepseek.com  (deepseek.json)", listed.Output);
        Assert.DoesNotContain("balance", listed.Output);
    }

    /// <summary>A deepseek provider whose key is a test key in a file under <paramref name="dir"/>, which the test cleans up.</summary>
    private static ProviderConfig DeepSeek(string dir)
    {
        string keyFile = Path.Combine(dir, "deepseek-test.key");
        File.WriteAllText(keyFile, "sk-test");
        return new() { Type = ProviderType.DeepSeek, ApiKey = SecretRef.Parse("{file:" + keyFile.Replace('\\', '/') + "}") };
    }

    private static SessionHarness Harness(string connection = $$"""{ "type": "deepseek", "apiKey": "{{UnsetKey}}" }""") =>
        new(paths => SessionHarness.AddProviderFile(
            paths,
            "deepseek",
            $$"""{ "connection": {{connection}}, "models": { "flash": { "id": "deepseek-v4-flash", "contextWindow": 1048576 } } }"""));

    // ---- the account reader
    private static DeepSeekAccount Reader(TempDir dir, HttpMessageHandler http, string? address = null) => new("deepseek", DeepSeek(dir.Path), new HttpClient(http), address);

    private sealed class Hanging : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }
}
