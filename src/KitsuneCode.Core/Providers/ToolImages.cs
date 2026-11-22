using System.Text;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Core.Providers;

/// <summary>Which of a tool call's images go to a vision model, and the text for the ones that don't.</summary>
static class ToolImages
{
    public sealed record Sendable(string Text, IReadOnlyList<(string MimeType, string Base64)> Images);

    public static Sendable For(ToolCallPart call)
    {
        var text = new StringBuilder(call.Output);
        var images = new List<(string, string)>();
        foreach (var image in call.Images)
        {
            if (image.TooLargeToSend)
                text.Append($"\n(The image {image.Path} is {image.Bytes / (1024.0 * 1024.0):0.0} MB, over the {ToolImage.MaxSendBytes / (1024 * 1024)} MB limit, so it was not sent.)");
            else if (!File.Exists(image.Path))
                text.Append($"\n(The image file {image.Path} is gone, so it was not sent.)");
            else
                images.Add((image.MimeType, Convert.ToBase64String(File.ReadAllBytes(image.Path))));
        }
        return new Sendable(text.ToString(), images);
    }
}
