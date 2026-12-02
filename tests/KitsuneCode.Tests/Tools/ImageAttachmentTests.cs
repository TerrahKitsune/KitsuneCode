using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using KitsuneCode.Tests.Providers;

namespace KitsuneCode.Tests.Tools;

public sealed class ImageAttachmentTests : IDisposable
{
    // A 3x2 PNG.
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAIAAAASFvFNAAAAEklEQVR4nGP4z8DAwMDAwMDAAAAZ/wH/2X1TjwAAAABJRU5ErkJggg==");
    private static readonly ModelRef Local = new("local", "llama", "local");
    private static readonly ModelRef Opus = new("opus", "anthropic", "claude-opus-5-5");

    private readonly TempDir _dir = new();

    private ToolContext Context => new() { SessionId = "s", WorkingFolder = _dir.Path, SessionLogDir = _dir.Combine("log"), CallId = "c1" };

    public void Dispose()
    {
        _dir.Dispose();
        Environment.SetEnvironmentVariable("KC_TEST_ATTACH_KEY", null);
    }

    [Fact]
    public async Task Read_returns_an_image_file_as_an_image_with_a_placeholder_for_models_that_cannot_see_it()
    {
        File.WriteAllBytes(_dir.Combine("shot.png"), Png);
        var result = await new ReadTool(new FileReadTracker(), 51200).ExecuteAsync(Args(new { filePath = "shot.png" }), Context, CancellationToken.None);

        var image = Assert.Single(result.Images);
        Assert.Equal("image/png", image.MimeType);
        Assert.Equal("3x2", image.Size);
        Assert.Equal(Png, File.ReadAllBytes(image.Path));
        Assert.StartsWith(image.Placeholder, result.Output);
        Assert.False(result.IsError);
    }

    [Theory]
    [InlineData("a.jpg", "image/jpeg")]
    [InlineData("a.JPEG", "image/jpeg")]
    [InlineData("a.gif", "image/gif")]
    [InlineData("a.webp", "image/webp")]
    [InlineData("a.txt", null)]
    public void Only_the_four_image_types_are_images(string file, string? mime) => Assert.Equal(mime, ReadTool.ImageMimeType(file));

    [Fact]
    public async Task An_image_over_the_size_limit_is_not_sent_and_says_so()
    {
        byte[] big = [.. Png, .. new byte[(int)ToolImage.MaxSendBytes]];
        File.WriteAllBytes(_dir.Combine("big.png"), big);
        var result = await new ReadTool(new FileReadTracker(), 51200).ExecuteAsync(Args(new { filePath = "big.png" }), Context, CancellationToken.None);

        Assert.Contains("over the 5 MB limit", result.Output);
        Assert.True(Assert.Single(result.Images).TooLargeToSend);
    }

    [Fact]
    public async Task OpenAI_sends_an_attached_image_to_vision_models_and_a_placeholder_to_others()
    {
        string path = _dir.Combine("p.png");
        File.WriteAllBytes(path, Png);
        var history = HistoryWithAttachedImage(path);

        var vision = (await BodyAsync(history, vision: true))["messages"]!.AsArray().Single(m => (string?)m!["role"] == "user")!["content"]!.AsArray();
        Assert.Equal("what is this? [image 1]", (string?)vision[0]!["text"]);
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(Png), (string?)vision[1]!["image_url"]!["url"]);

        var plain = (await BodyAsync(history, vision: false))["messages"]!.AsArray().Single(m => (string?)m!["role"] == "user")!["content"]!.GetValue<string>();
        Assert.Equal("what is this? [image 1]\n[image image/png] " + path, plain);
    }

    [Fact]
    public async Task Anthropic_sends_an_attached_image_as_an_image_block_next_to_the_text()
    {
        string path = _dir.Combine("p.png");
        File.WriteAllBytes(path, Png);
        var history = HistoryWithAttachedImage(path);
        history[0].Model = Opus;

        Environment.SetEnvironmentVariable("KC_TEST_ATTACH_KEY", "k");
        var http = new FakeHttp().Fixture("anthropic/thinking-text.sse");
        var provider = new AnthropicProvider("anthropic", new ProviderConfig { Type = ProviderType.Anthropic, ApiKey = SecretRef.Parse("{env:KC_TEST_ATTACH_KEY}") }, http.Client());
        var config = new ModelConfig { Provider = "anthropic", Id = "claude-opus-5-5", Vision = true };
        await foreach (var _ in provider.StreamAsync(new ChatRequest(Opus, config, "s", history, [], null), CancellationToken.None))
        {
        }

        var content = JsonNode.Parse(http.Bodies[0])!["messages"]!.AsArray()[0]!["content"]!.AsArray();
        Assert.Equal("text", (string?)content[0]!["type"]);
        Assert.Equal("image", (string?)content[1]!["type"]);
        Assert.Equal(Convert.ToBase64String(Png), (string?)content[1]!["source"]!["data"]);
    }

    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

    private static List<Message> HistoryWithAttachedImage(string path)
    {
        var image = new ToolImage(path, "image/png", 3, 2, Png.Length);
        return [new() { SessionId = "s", Role = Role.User, AgentHash = "a", Model = Local, Parts = { new TextPart { Text = "what is this? [image 1]" }, new ImagePart { Image = image } } }];
    }

    private static async Task<JsonNode> BodyAsync(List<Message> history, bool vision)
    {
        var http = new FakeHttp().Fixture("llama/reasoning-text.sse");
        var provider = new OpenAIProvider("llama", new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "http://x/v1" }, http.Client());
        var config = new ModelConfig { Provider = "llama", Id = "local", Vision = vision };
        await foreach (var _ in provider.StreamAsync(new ChatRequest(Local, config, "s", history, [], null), CancellationToken.None))
        {
        }
        return JsonNode.Parse(http.Bodies[0])!;
    }
}
