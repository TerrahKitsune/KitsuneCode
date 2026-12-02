using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Export;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Storage;
using KitsuneCode.Core.Tools;
using KitsuneCode.Storage.Sqlite;

namespace KitsuneCode.Tests.Providers;

public sealed class ImageTests : IDisposable
{
    // A 3x2 PNG (header only matters for dimensions; the bytes are sent as they are).
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAIAAAASFvFNAAAAEklEQVR4nGP4z8DAwMDAwMDAAAAZ/wH/2X1TjwAAAABJRU5ErkJggg==");

    private static readonly ModelRef Local = new("local", "llama", "local");

    private static readonly ModelRef Opus = new("opus", "anthropic", "claude-opus-5-5");

    // The key variables these tests set are cleared when the class is done with them.
    public void Dispose()
    {
        Environment.SetEnvironmentVariable("KC_TEST_IMG_KEY", null);
    }

    [Fact]
    public void Saved_images_know_their_size_and_placeholder()
    {
        using var dir = new TempDir();
        var image = ToolImage.Save(Png, "image/png", dir.Path, "c9", 2);
        Assert.Equal(Path.Combine(dir.Path, "images", "c9-2.png"), image.Path);
        Assert.Equal((3, 2, "3x2"), (image.Width!.Value, image.Height!.Value, image.Size));
        Assert.Equal($"[image image/png] {image.Path}", image.Placeholder);
        Assert.Equal(Png, File.ReadAllBytes(image.Path));
    }

    [Fact]
    public async Task OpenAI_vision_models_get_the_image_in_the_tool_message()
    {
        using var dir = new TempDir();
        var (history, image) = History(dir, Local);
        var tool = (await OpenAIBody(history, vision: true))["messages"]!.AsArray().Single(m => (string?)m!["role"] == "tool")!;
        var content = tool["content"]!.AsArray();
        Assert.Equal(("text", image.Placeholder), ((string?)content[0]!["type"], (string?)content[0]!["text"]));
        Assert.Equal("image_url", (string?)content[1]!["type"]);
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(Png), (string?)content[1]!["image_url"]!["url"]);

        var plain = (await OpenAIBody(history, vision: false))["messages"]!.AsArray().Single(m => (string?)m!["role"] == "tool")!;
        Assert.Equal(image.Placeholder, (string?)plain["content"]);
    }

    [Fact]
    public async Task Anthropic_vision_models_get_image_blocks_in_the_tool_result()
    {
        using var dir = new TempDir();
        var (history, image) = History(dir, Opus);
        var result = (await AnthropicBody(history, vision: true))["messages"]![2]!["content"]![0]!;
        Assert.Equal("tool_result", (string?)result["type"]);
        var content = result["content"]!.AsArray();
        Assert.Equal(image.Placeholder, (string?)content[0]!["text"]);
        Assert.Equal(("image", "base64", "image/png", Convert.ToBase64String(Png)),
            ((string?)content[1]!["type"], (string?)content[1]!["source"]!["type"], (string?)content[1]!["source"]!["media_type"], (string?)content[1]!["source"]!["data"]));

        var plain = (await AnthropicBody(history, vision: false))["messages"]![2]!["content"]![0]!;
        Assert.Equal(image.Placeholder, (string?)plain["content"]);
    }

    [Fact]
    public async Task Anthropic_gets_a_note_instead_of_an_image_type_it_does_not_take()
    {
        using var dir = new TempDir();
        var image = ToolImage.Save(Png, "image/bmp", dir.Path, "call-1", 1);
        var call = new ToolCallPart { CallId = "call-1", Tool = "shot", Input = JsonDocument.Parse("{}").RootElement, Output = image.Placeholder, Status = ToolStatus.Ok, Images = [image] };
        List<Message> history = [
            new() { SessionId = "s", Role = Role.User, AgentHash = "a", Model = Opus, Parts = { new TextPart { Text = "look" } } },
            new() { SessionId = "s", Role = Role.Assistant, AgentHash = "a", Model = Opus, Parts = { call } },
        ];
        var result = (await AnthropicBody(history, vision: true))["messages"]![2]!["content"]![0]!["content"]!.AsArray();
        var block = Assert.Single(result);
        Assert.Equal("text", (string?)block!["type"]);
        Assert.Contains("image/bmp, a type this model doesn't take", (string?)block["text"]);
    }

    [Fact]
    public async Task Images_over_5_MB_get_the_placeholder_and_a_note()
    {
        using var dir = new TempDir();
        var big = new byte[ToolImage.MaxSendBytes + 1];
        Png.CopyTo(big, 0);
        var (history, image) = History(dir, Local, big);
        var tool = (await OpenAIBody(history, vision: true))["messages"]!.AsArray().Single(m => (string?)m!["role"] == "tool")!;
        var content = tool["content"]!.AsArray();
        Assert.Single(content);
        Assert.StartsWith(image.Placeholder + "\n(The image ", (string?)content[0]!["text"]);
        Assert.Contains("over the 5 MB limit, so it was not sent", (string?)content[0]!["text"]);

        var (anthropicHistory, _) = History(dir, Opus, big);
        var result = (await AnthropicBody(anthropicHistory, vision: true))["messages"]![2]!["content"]![0]!["content"]!.AsArray();
        Assert.Single(result);
    }

    [Fact]
    public void Images_are_stored_and_exported_by_path()
    {
        using var dir = new TempDir();
        using var store = new SqliteSessionStore(dir.Combine("sessions.db"));
        store.CreateSession(new SessionInfo { Id = "s", Folder = dir.Path });
        store.SaveAgentSnapshot("s", new AgentSnapshot("a", "build", "{}"));
        var (history, image) = History(dir, Local);
        foreach (var m in history)
        {
            store.AppendMessage(new Message { SessionId = "s", Role = m.Role, AgentHash = m.AgentHash, Model = m.Model, Parts = m.Parts });
        }

        Assert.Equal(image, store.Messages("s")[1].ToolCalls.Single().Images.Single());
        var exported = SessionExporter.Export(store, "s")["messages"]![1]!["parts"]![0]!["images"]![0]!;
        Assert.Equal((image.Path, "image/png", 3, 2), ((string?)exported["path"], (string?)exported["mimeType"], (int)exported["width"]!, (int)exported["height"]!));
    }

    private static (List<Message> History, ToolImage Image) History(TempDir dir, ModelRef model, byte[]? data = null)
    {
        var image = ToolImage.Save(data ?? Png, "image/png", dir.Path, "call-1", 1);
        var call = new ToolCallPart { CallId = "call-1", Tool = "mcp__mgba__screenshot", Input = JsonDocument.Parse("{}").RootElement, Output = image.Placeholder, Status = ToolStatus.Ok, Images = [image] };
        return ([
            new() { SessionId = "s", Role = Role.User, AgentHash = "a", Model = model, Parts = { new TextPart { Text = "look" } } },
            new() { SessionId = "s", Role = Role.Assistant, AgentHash = "a", Model = model, Parts = { call } },
        ], image);
    }

    private static async Task<JsonNode> OpenAIBody(List<Message> history, bool vision)
    {
        var http = new FakeHttp().Fixture("llama/reasoning-text.sse");
        var provider = new OpenAIProvider("llama", new ProviderConfig { Type = ProviderType.OpenAI, BaseUrl = "http://x/v1" }, http.Client());
        var config = new ModelConfig { Provider = "llama", Id = "local", Vision = vision };
        await foreach (var _ in provider.StreamAsync(new ChatRequest(Local, config, "s", history, [], null), CancellationToken.None))
        {
        }
        return JsonNode.Parse(http.Bodies[0])!;
    }

    private static async Task<JsonNode> AnthropicBody(List<Message> history, bool vision)
    {
        Environment.SetEnvironmentVariable("KC_TEST_IMG_KEY", "k");
        var http = new FakeHttp().Fixture("anthropic/thinking-text.sse");
        var provider = new AnthropicProvider("anthropic", new ProviderConfig { Type = ProviderType.Anthropic, ApiKey = SecretRef.Parse("{env:KC_TEST_IMG_KEY}") }, http.Client());
        var config = new ModelConfig { Provider = "anthropic", Id = "claude-opus-5-5", Vision = vision };
        await foreach (var _ in provider.StreamAsync(new ChatRequest(Opus, config, "s", history, [], null), CancellationToken.None))
        {
        }
        return JsonNode.Parse(http.Bodies[0])!;
    }
}
