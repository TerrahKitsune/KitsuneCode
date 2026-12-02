using System.Text;

namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>Reads and writes text files in the encoding they already have.</summary>
internal static class TextFile
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// The text and encoding of a file: a byte order mark decides (UTF-8, UTF-16 or UTF-32); without one the file
    /// must be valid UTF-8. Null when it isn't, so a caller never rewrites, say, a Windows-1252 file as UTF-8.
    /// </summary>
    public static (string Text, Encoding Encoding)? Read(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        foreach (var encoding in new Encoding[] { new UTF32Encoding(false, true), new UTF32Encoding(true, true), new UTF8Encoding(true), new UnicodeEncoding(false, true), new UnicodeEncoding(true, true) })
        {
            var preamble = encoding.GetPreamble();
            if (bytes.AsSpan().StartsWith(preamble))
            {
                return (encoding.GetString(bytes, preamble.Length, bytes.Length - preamble.Length), encoding);
            }
        }
        try
        {
            return (StrictUtf8.GetString(bytes), new UTF8Encoding(false));
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>The encoding to keep when replacing a file: its own when it can be read, else UTF-8 without a BOM.</summary>
    public static Encoding EncodingOf(string path) =>
        File.Exists(path) && Read(path) is { } existing ? existing.Encoding : new UTF8Encoding(false);
}
