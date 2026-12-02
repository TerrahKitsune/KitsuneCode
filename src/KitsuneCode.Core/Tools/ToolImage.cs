using System.Buffers.Binary;

namespace KitsuneCode.Core.Tools;

/// <summary>An image a tool returned, saved in the session's log folder. Sent to vision models; a placeholder for others.</summary>
public sealed record ToolImage(string Path, string MimeType, int? Width, int? Height, long Bytes)
{
    /// <summary>Images above this size are not sent; the model gets the placeholder and a note.</summary>
    public const long MaxSendBytes = 5 * 1024 * 1024;

    public string Size => Width is { } w && Height is { } h ? $"{w}x{h}" : "unknown size";

    /// <summary>The text models without vision see for it.</summary>
    public string Placeholder => $"[image {MimeType}] {Path}";

    public bool TooLargeToSend => Bytes > MaxSendBytes;

    /// <summary>Saves decoded image data as <c>images\&lt;callId&gt;-&lt;n&gt;.&lt;ext&gt;</c> under the session's log folder.</summary>
    public static ToolImage Save(byte[] data, string mimeType, string sessionLogDir, string callId, int index)
    {
        string extension = mimeType switch
        {
            "image/png" => "png", "image/jpeg" => "jpg", "image/gif" => "gif", "image/webp" => "webp", _ => "bin",
        };
        string path = System.IO.Path.Combine(sessionLogDir, "images", $"{BuiltIn.ToolPaths.SafeFileName(callId)}-{index}.{extension}");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        var (width, height) = Dimensions(data);
        return new ToolImage(path, mimeType, width, height, data.LongLength);
    }

    /// <summary>Width and height from a PNG, GIF or JPEG header; null when the format isn't one of those.</summary>
    public static (int? Width, int? Height) Dimensions(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return (BinaryPrimitives.ReadInt32BigEndian(data[16..]), BinaryPrimitives.ReadInt32BigEndian(data[20..]));
        }

        if (data.Length >= 10 && data[0] == 'G' && data[1] == 'I' && data[2] == 'F')
        {
            return (BinaryPrimitives.ReadUInt16LittleEndian(data[6..]), BinaryPrimitives.ReadUInt16LittleEndian(data[8..]));
        }

        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
        {
            int i = 2;
            while (i + 9 < data.Length)
            {
                if (data[i] != 0xFF)
                {
                    i++;
                    continue;
                }
                byte marker = data[i + 1];
                int length = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 2)..]);
                bool startOfFrame = marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC;
                if (startOfFrame)
                {
                    return (BinaryPrimitives.ReadUInt16BigEndian(data[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(data[(i + 5)..]));
                }

                i += 2 + length;
            }
        }
        return (null, null);
    }
}
