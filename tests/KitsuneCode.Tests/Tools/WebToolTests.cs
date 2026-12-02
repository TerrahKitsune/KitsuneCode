using System.Net;
using System.Text.Json;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.Web;
using KitsuneCode.Tests.Providers;

namespace KitsuneCode.Tests.Tools;

public sealed class WebToolTests : IDisposable
{
    private const string Page = """
        <html><head><title>Foxes</title><style>body { color: red }</style><script>alert('x')</script></head>
        <body><h1>Red foxes</h1><p>The <b>red fox</b> is a <a href="https://example.com/canid">canid</a>.</p>
        <ul><li>quick</li><li>brown</li></ul><noscript>enable js</noscript></body></html>
        """;

    // ---- websearch
    private const string TavilyReply = """
        { "query": "red fox", "results": [
          { "title": "Red fox - Wikipedia", "url": "https://en.wikipedia.org/wiki/Red_fox", "content": "The red fox\nis the largest.", "score": 0.9 },
          { "title": "Fox facts", "url": "https://example.com/fox", "content": "Foxes live in dens.", "score": 0.5 } ] }
        """;

    private readonly TempDir _dir = new();

    private ToolContext Context => new() { SessionId = "s", WorkingFolder = _dir.Path, SessionLogDir = _dir.Combine("log"), CallId = "c" };

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task A_page_becomes_markdown_without_scripts_and_styles()
    {
        var result = await Fetch(new FakeHttp().Respond(HttpStatusCode.OK, Page, "text/html"), new { url = "https://example.com/foxes" }, Context);

        Assert.False(result.IsError);
        Assert.Contains("# Red foxes", result.Output);
        Assert.Contains("**red fox**", result.Output);
        Assert.Contains("[canid](https://example.com/canid)", result.Output);
        Assert.Contains("- quick", result.Output);
        Assert.DoesNotContain("alert", result.Output);
        Assert.DoesNotContain("color: red", result.Output);
        Assert.DoesNotContain("enable js", result.Output);
    }

    [Fact]
    public async Task Text_format_gives_the_visible_text_only()
    {
        var result = await Fetch(new FakeHttp().Respond(HttpStatusCode.OK, Page, "text/html"), new { url = "https://example.com/foxes", format = "text" }, Context);

        Assert.Contains("Red foxes", result.Output);
        Assert.Contains("The red fox is a canid.", result.Output.Replace("\n", " ").Replace("  ", " "));
        Assert.DoesNotContain("<", result.Output);
        Assert.DoesNotContain("alert", result.Output);
    }

    [Fact]
    public async Task Plain_text_and_json_are_returned_as_they_are()
    {
        var json = await Fetch(new FakeHttp().Respond(HttpStatusCode.OK, "{\"a\": 1}", "application/json"), new { url = "https://example.com/a.json" }, Context);
        Assert.Equal("{\"a\": 1}", json.Output);
    }

    [Theory]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("ftp://example.com/x")]
    [InlineData("javascript:alert(1)")]
    [InlineData("not a url")]
    public async Task Only_http_and_https_urls_are_fetched(string url)
    {
        var http = new FakeHttp();
        var result = await Fetch(http, new { url }, Context);

        Assert.True(result.IsError);
        Assert.Contains("Only http and https", result.Output);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Errors_binary_content_and_unreachable_hosts_are_reported_as_tool_errors()
    {
        var missing = await Fetch(new FakeHttp().Respond(HttpStatusCode.NotFound, "no", "text/plain"), new { url = "https://example.com/x" }, Context);
        Assert.Contains("HTTP 404", missing.Output);

        var binary = await Fetch(new FakeHttp().Respond(HttpStatusCode.OK, "PK", "application/zip"), new { url = "https://example.com/x.zip" }, Context);
        Assert.Contains("application/zip", binary.Output);
        Assert.True(binary.IsError);

        var down = await Fetch(new FakeHttp().Throw(new HttpRequestException("name not resolved")), new { url = "https://nowhere.invalid/" }, Context);
        Assert.Contains("name not resolved", down.Output);
    }

    [Fact]
    public async Task A_body_that_stalls_after_the_headers_times_out()
    {
        var web = new WebFetchTool(new HttpClient(new StreamingHandler(() => new StalledContent())), TimeSpan.FromMilliseconds(300));
        var result = await web.ExecuteAsync(Args(new { url = "https://example.com/slow" }), Context, TestContext.Current.CancellationToken);
        Assert.True(result.IsError);
        Assert.Contains("timed out", result.Output);
    }

    [Fact]
    public async Task A_page_over_the_download_limit_is_cut_and_the_model_is_told()
    {
        string body = new('a', WebFetchTool.MaxDownloadBytes + 1000);
        var result = await Fetch(new FakeHttp().Respond(HttpStatusCode.OK, body, "text/plain"), new { url = "https://example.com/huge" }, Context);
        Assert.False(result.IsError);
        Assert.Contains("larger than 5 MB", result.Output);
        Assert.True(result.Output.Length < WebFetchTool.MaxDownloadBytes + 200);
    }

    [Fact]
    public async Task A_page_in_windows_1252_is_decoded_with_its_charset()
    {
        byte[] bytes = [0x63, 0x61, 0x66, 0xE9]; // "café" in windows-1252
        var http = new FakeHttp().Respond(HttpStatusCode.OK, string.Empty, "text/plain", r =>
        {
            r.Content = new ByteArrayContent(bytes);
            r.Content.Headers.ContentType = new("text/plain") { CharSet = "windows-1252" };
        });
        Assert.Equal("café", (await Fetch(http, new { url = "https://example.com/old" }, Context)).Output);
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void Only_public_addresses_are_reachable(string address, bool expected) =>
        Assert.Equal(expected, WebFetchTool.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("64:ff9b::7f00:1", false)]
    [InlineData("64:ff9b::808:808", true)]
    [InlineData("2002:7f00:1::", false)]
    [InlineData("2002:a00:1::1", false)]
    [InlineData("2002:808:808::", true)]
    [InlineData("::127.0.0.1", false)]
    [InlineData("::10.0.0.1", false)]
    [InlineData("192.0.0.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("198.19.255.255", false)]
    [InlineData("198.20.0.1", true)]
    public void Addresses_that_carry_an_IPv4_address_or_sit_in_special_IPv4_ranges_are_not_public(string address, bool expected) =>
        Assert.Equal(expected, WebFetchTool.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public void The_real_client_connects_directly_so_the_address_check_applies_to_the_page_and_keeps_no_cookies()
    {
        using var handler = WebFetchTool.CreateHandler();
        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
    }

    [Theory]
    [InlineData(20000)]
    [InlineData(501)]
    public async Task A_page_nested_too_deeply_is_refused_instead_of_overflowing_the_stack(int depth)
    {
        string html = "<html><body>" + string.Concat(Enumerable.Repeat("<div>", depth)) + "x" + string.Concat(Enumerable.Repeat("</div>", depth)) + "</body></html>";
        foreach (var format in new[] { "markdown", "text" })
        {
            var result = await Fetch(new FakeHttp().Respond(HttpStatusCode.OK, html, "text/html"), new { url = "https://example.com/deep", format }, Context);
            Assert.True(result.IsError);
            Assert.Contains("too deep", result.Output);
        }
    }

    [Fact]
    public async Task A_page_as_deep_as_the_limit_still_converts()
    {
        string html = "<html><body>" + string.Concat(Enumerable.Repeat("<div>", 200)) + "deep text" + string.Concat(Enumerable.Repeat("</div>", 200)) + "</body></html>";
        var result = await Fetch(new FakeHttp().Respond(HttpStatusCode.OK, html, "text/html"), new { url = "https://example.com/deep", format = "text" }, Context);
        Assert.False(result.IsError);
        Assert.Contains("deep text", result.Output);
    }

    [Fact]
    public async Task A_media_type_is_read_whatever_its_case()
    {
        var result = await Fetch(new FakeHttp().Respond(HttpStatusCode.OK, Page, "TEXT/HTML"), new { url = "https://example.com/foxes" }, Context);
        Assert.False(result.IsError);
        Assert.Contains("# Red foxes", result.Output);
    }

    [Fact]
    public void A_search_result_with_a_field_that_is_not_text_is_read_as_empty_text()
    {
        var results = TavilySearchProvider.Parse("""{ "results": [ { "title": 5, "url": "https://a.example", "content": { "x": 1 } } ] }""");
        var result = Assert.Single(results);
        Assert.Equal(string.Empty, result.Title);
        Assert.Equal("https://a.example", result.Url);
        Assert.Equal(string.Empty, result.Snippet);
    }

    [Fact]
    public async Task The_real_client_refuses_a_local_address_before_connecting()
    {
        using var client = WebFetchTool.CreateHttpClient();
        var result = await new WebFetchTool(client).ExecuteAsync(Args(new { url = "http://127.0.0.1:9/" }), Context, TestContext.Current.CancellationToken);
        Assert.True(result.IsError);
        Assert.Contains("private network", result.Output);
    }

    [Fact]
    public async Task A_long_page_is_cut_with_a_note_and_the_full_text_saved_by_the_gate()
    {
        string html = "<html><body>" + string.Concat(Enumerable.Range(1, 3000).Select(i => $"<p>paragraph number {i}</p>")) + "</body></html>";
        var web = new WebFetchTool(new FakeHttp().Respond(HttpStatusCode.OK, html, "text/html").Client());
        var agent = new AgentConfig { Name = "t", Tools = new() { ["webfetch"] = Permission.Allow }, Output = new OutputLimits { MaxLines = 100, MaxBytes = 51200 } };
        var box = new GatedToolBox(agent, [web], new SessionPermissions(), new DenyingPermissionPrompt());

        var result = await box.RunAsync("webfetch", Args(new { url = "https://example.com/long" }), Context, CancellationToken.None);

        Assert.True(result.Truncated);
        Assert.Contains("paragraph number 1", result.Output);
        Assert.DoesNotContain("paragraph number 1500", result.Output);
        Assert.Contains("paragraph number 3000", File.ReadAllText(result.FullOutputPath!));
    }

    [Fact]
    public async Task Tavily_gets_the_query_and_count_with_the_key_as_a_bearer_token_and_results_come_back_as_title_url_snippet()
    {
        var http = new FakeHttp().Respond(HttpStatusCode.OK, TavilyReply);
        var tool = new WebSearchTool(new TavilySearchProvider(Key("tvly-secret"), http.Client()));

        var result = await tool.ExecuteAsync(Args(new { query = "red fox", maxResults = 2 }), Context, CancellationToken.None);

        Assert.Equal("https://api.tavily.com/search", http.Requests[0].RequestUri!.ToString());
        Assert.Equal("Bearer", http.Requests[0].Headers.Authorization!.Scheme);
        Assert.Equal("tvly-secret", http.Requests[0].Headers.Authorization!.Parameter);
        var sent = JsonDocument.Parse(http.Bodies[0]).RootElement;
        Assert.Equal("red fox", sent.GetProperty("query").GetString());
        Assert.Equal(2, sent.GetProperty("max_results").GetInt32());
        Assert.DoesNotContain("tvly-secret", http.Bodies[0]);

        Assert.Equal("1. Red fox - Wikipedia\n   https://en.wikipedia.org/wiki/Red_fox\n   The red fox is the largest.\n\n2. Fox facts\n   https://example.com/fox\n   Foxes live in dens.", result.Output);
        Assert.DoesNotContain("tvly-secret", result.Output);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "rejected")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate limiting")]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500")]
    public async Task Search_failures_are_tool_errors_that_never_contain_the_key(HttpStatusCode status, string expected)
    {
        var http = new FakeHttp().Respond(status, "{\"detail\": \"echo tvly-secret\"}");
        var result = await new WebSearchTool(new TavilySearchProvider(Key("tvly-secret"), http.Client()))
            .ExecuteAsync(Args(new { query = "x" }), Context, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains(expected, result.Output);
        Assert.DoesNotContain("tvly-secret", result.Output);
    }

    [Fact]
    public async Task A_missing_key_file_says_search_is_not_set_up_without_naming_a_value()
    {
        var provider = new TavilySearchProvider(SecretRef.Parse("{env:KC_TEST_NO_SUCH_TAVILY_KEY}"), new FakeHttp().Client());
        var result = await new WebSearchTool(provider).ExecuteAsync(Args(new { query = "x" }), Context, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("not set up", result.Output);
    }

    [Fact]
    public async Task No_results_and_the_default_and_maximum_counts()
    {
        var http = new FakeHttp().Respond(HttpStatusCode.OK, "{\"results\": []}").Respond(HttpStatusCode.OK, TavilyReply);
        var tool = new WebSearchTool(new TavilySearchProvider(Key("k"), http.Client()));

        Assert.Equal("No results for \"x\".", (await tool.ExecuteAsync(Args(new { query = "x" }), Context, CancellationToken.None)).Output);
        Assert.Equal(5, JsonDocument.Parse(http.Bodies[0]).RootElement.GetProperty("max_results").GetInt32());
        await tool.ExecuteAsync(Args(new { query = "x", maxResults = 500 }), Context, CancellationToken.None);
        Assert.Equal(20, JsonDocument.Parse(http.Bodies[1]).RootElement.GetProperty("max_results").GetInt32());
    }

    // ---- configuration
    [Fact]
    public void Websearch_is_only_offered_with_a_provider_and_webfetch_with_a_client()
    {
        var agent = new AgentConfig { Name = "t" };
        var shell = new ShellConfig { Kind = ShellKind.Bash, Path = @"C:\Program Files\Git\bin\bash.exe" };
        var tracker = new KitsuneCode.Core.Tools.BuiltIn.FileReadTracker();

        string[] without = [.. BuiltInTools.Create(agent, shell, tracker).Select(t => t.Name)];
        Assert.DoesNotContain("websearch", without);
        Assert.DoesNotContain("webfetch", without);

        var provider = new TavilySearchProvider(Key("k"), new FakeHttp().Client());
        string[] with = [.. BuiltInTools.Create(agent, shell, tracker, new FakeHttp().Client(), provider).Select(t => t.Name)];
        Assert.Contains("websearch", with);
        Assert.Contains("webfetch", with);
    }

    [Fact]
    public void The_search_setting_is_read_and_checked_and_first_run_agents_ask_before_a_fetch_and_allow_a_search()
    {
        using var h = new Agent.SessionHarness(paths => File.WriteAllText(paths.ConfigFile, File.ReadAllText(paths.ConfigFile).Replace(
            "\"defaults\":", "\"search\": { \"provider\": \"tavily\", \"apiKey\": \"{env:TAVILY_API_KEY}\" }, \"defaults\":")));
        var config = h.Services().Config;
        Assert.Equal("tavily", config.App.Search!.Provider);
        Assert.Equal("{env:TAVILY_API_KEY}", config.App.Search.ApiKey!.Reference);
        foreach (var agent in new[] { "build", "plan" })
        {
            Assert.Equal(Permission.Ask, config.Agent(agent).Tools["webfetch"]); // a fetched address can carry what the model read
            Assert.Equal(Permission.Allow, config.Agent(agent).Tools["websearch"]);
        }

        using var unknown = new Agent.SessionHarness(paths => File.WriteAllText(paths.ConfigFile, File.ReadAllText(paths.ConfigFile).Replace(
            "\"defaults\":", "\"search\": { \"provider\": \"nope\", \"apiKey\": \"{env:X}\" }, \"defaults\":")));
        Assert.Contains("search.provider", Assert.Throws<ConfigException>(() => unknown.Services()).Message);
        using var noKey = new Agent.SessionHarness(paths => File.WriteAllText(paths.ConfigFile, File.ReadAllText(paths.ConfigFile).Replace(
            "\"defaults\":", "\"search\": { \"provider\": \"tavily\" }, \"defaults\":")));
        Assert.Contains("search.apiKey", Assert.Throws<ConfigException>(() => noKey.Services()).Message);
    }

    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

    private static Task<ToolResult> Fetch(FakeHttp http, object args, ToolContext context) =>
        new WebFetchTool(http.Client()).ExecuteAsync(Args(args), context, CancellationToken.None);

    private SecretRef Key(string value) => SecretRef.Parse($"{{file:{_dir.File("key.txt", value)}}}");

    private sealed class StreamingHandler(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });
    }

    /// <summary>A body that sends one byte and then nothing, like a server that trickles.</summary>
    private sealed class StalledContent : HttpContent
    {
        public StalledContent() => Headers.ContentType = new("text/plain");

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) => await Task.Delay(Timeout.Infinite);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => Task.FromResult<Stream>(new StalledStream());
    }

    private sealed class StalledStream : Stream
    {
        private bool _sent;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                buffer.Span[0] = (byte)'x';
                return 1;
            }
            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
