using System.Text;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Core.Providers;

/// <summary>Which of a tool call's images go to a vision model, and the text for the ones that don't.</summary>
internal static class ToolImages
{
    /// <summary>Separates a message's text from the placeholder lines of its images.</summary>
    public const string NL = "\n";

    /// <summary>The image types the Anthropic API takes.</summary>
    public static readonly IReadOnlySet<string> AnthropicTypes = new HashSet<string> { "image/jpeg", "image/png", "image/gif", "image/webp" };

    /// <summary>A tool call's output and images as they can be sent: the sendable images, and a note in the text for each that isn't.</summary>
    /// <param name="call">The tool call whose output is sent.</param>
    /// <param name="acceptedTypes">The image types the API takes; null takes any.</param>
    public static Sendable For(ToolCallPart call, IReadOnlySet<string>? acceptedTypes = null) => For(call.Output, call.Images, acceptedTypes);

    /// <summary>The same for any text with images: the sendable ones, and a note in the text for each that isn't.</summary>
    public static Sendable For(string output, IEnumerable<ToolImage> toolImages, IReadOnlySet<string>? acceptedTypes = null)
    {
        var text = new StringBuilder(output);
        var images = new List<(string, string)>();
        foreach (var image in toolImages)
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

    public sealed record Sendable(string Text, IReadOnlyList<(string MimeType, string Base64)> Images);
}
