using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Tests.Mcp;

public sealed class McpToolContentTests : IDisposable
{
    // A 3x2 PNG.
    private const string PngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAMAAAACCAIAAAASFvFNAAAAEklEQVR4nGP4z8DAwMDAwMDAAAAZ/wH/2X1TjwAAAABJRU5ErkJggg==";
    private static readonly byte[] Png = Convert.FromBase64String(PngBase64);

    private readonly TempDir _dir = new();

    private ToolContext Context => new() { SessionId = "s", WorkingFolder = _dir.Path, SessionLogDir = _dir.Path, CallId = "c1" };

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void A_data_uri_line_in_the_text_becomes_an_image_and_the_rest_of_the_text_stays()
    {
        var (text, images) = McpToolContent.Read([new TextContentBlock { Text = $"pic.png, PNG, 3x2\r\ndata:image/png;base64,{PngBase64}\r\nmore" }], Context);

        var image = Assert.Single(images);
        Assert.Equal(("image/png", 3, 2), (image.MimeType, image.Width, image.Height));
        Assert.Equal(Png, File.ReadAllBytes(image.Path));
        Assert.Equal($"pic.png, PNG, 3x2\r\n{image.Placeholder}\r\nmore", text);
    }

    [Theory]
    [InlineData("see data:image/png;base64,iVBORw0KGgo= inline")] // not a line of its own
    [InlineData("data:text/plain;base64,aGVsbG8=")] // not an image
    [InlineData("data:image/png;base64,abc")] // not valid base64
    public void Other_data_uris_stay_text(string line)
    {
        var (text, images) = McpToolContent.Read([new TextContentBlock { Text = line }], Context);
        Assert.Empty(images);
        Assert.Equal(line, text);
    }

    [Fact]
    public void Image_blocks_and_data_uri_lines_are_numbered_in_order()
    {
        var (text, images) = McpToolContent.Read(
            [ImageContentBlock.FromBytes(Png, "image/png"), new TextContentBlock { Text = $"data:image/png;base64,{PngBase64}" }], Context);

        Assert.Equal(2, images.Count);
        Assert.EndsWith("c1-1.png", images[0].Path);
        Assert.EndsWith("c1-2.png", images[1].Path);
        Assert.Equal($"{images[0].Placeholder}\n{images[1].Placeholder}", text);
    }
}
