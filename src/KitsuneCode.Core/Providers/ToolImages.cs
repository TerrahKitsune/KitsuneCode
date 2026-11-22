using System.Text;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Core.Providers;

/// <summary>Which of a tool call's images go to a vision model, and the text for the ones that don't.</summary>
static class ToolImages
{
    public sealed record Sendable(string Text, IReadOnlyList<(string MimeType, string Base64)> Images);

    /// <summary>The image types the Anthropic API takes.</summary>
    public static readonly IReadOnlySet<string> AnthropicTypes = new HashSet<string> { "image/jpeg", "image/png", "image/gif", "image/webp" };

    /// <param name="acceptedTypes">The image types the API takes; null takes any.</param>
    public static Sendable For(ToolCallPart call, IReadOnlySet<string>? acceptedTypes = null)
    {
        var text = new StringBuilder(call.Output);
        var images = new List<(string, string)>();
        foreach (var image in call.Images)
        {
            if (acceptedTypes is not null && !acceptedTypes.Contains(image.MimeType))
            {
                text.Append($"\n(The image {image.Path} is {image.MimeType}, a type this model doesn't take, so it was not sent.)");
                continue;
            }
            if (image.TooLargeToSend)
            {
                text.Append($"\n(The image {image.Path} is {image.Bytes / (1024.0 * 1024.0):0.0} MB, over the {ToolImage.MaxSendBytes / (1024 * 1024)} MB limit, so it was not sent.)");
                continue;
            }
            try
            {
                images.Add((image.MimeType, Convert.ToBase64String(File.ReadAllBytes(image.Path))));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                text.Append($"\n(The image file {image.Path} can't be read, so it was not sent.)");
            }
        }
        return new Sendable(text.ToString(), images);
    }
}
