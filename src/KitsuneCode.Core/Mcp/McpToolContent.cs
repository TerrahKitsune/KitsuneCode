using System.Text;
using System.Text.RegularExpressions;
using KitsuneCode.Core.Tools;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Core.Mcp;

/// <summary>An MCP tool result's content as the text and images of a <see cref="ToolResult"/>.</summary>
public static partial class McpToolContent
{
    public static (string Text, List<ToolImage> Images) Read(IEnumerable<ContentBlock> content, ToolContext context)
    {
        var text = new StringBuilder();
        var images = new List<ToolImage>();
        ToolImage Save(byte[] data, string mime)
        {
            var saved = ToolImage.Save(data, mime, context.SessionLogDir, context.CallId, images.Count + 1);
            images.Add(saved);
            return saved;
        }
        foreach (var block in content)
        {
            if (text.Length > 0)
            {
                text.Append('\n');
            }

            text.Append(block switch
            {
                ImageContentBlock image => Save(image.DecodedData.ToArray(), image.MimeType).Placeholder,
                TextContentBlock t => DataImageLine().Replace(t.Text, m =>
                    Base64(m.Groups[2].Value) is { } data ? Save(data, m.Groups[1].Value).Placeholder : m.Value),
                AudioContentBlock a => $"[audio {a.MimeType}]",
                EmbeddedResourceBlock r => $"[resource {r.Resource.Uri}]",
                ResourceLinkBlock l => $"[resource link {l.Uri}]",
                _ => $"[{block.Type}]",
            });
        }
        return (text.ToString(), images);
    }

    /// <summary>
    /// A line that is only an image as a <c>data:</c> URI. Servers that answer the llama.cpp web UI send images this way,
    /// in the text, since it takes them from there; they become images here too.
    /// </summary>
    [GeneratedRegex(@"^data:(image/(?:png|jpeg|gif|webp));base64,([A-Za-z0-9+/]+={0,2})(?=\r?$)", RegexOptions.Multiline)]
    private static partial Regex DataImageLine();

    private static byte[]? Base64(string text)
    {
        try
        {
            return Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
