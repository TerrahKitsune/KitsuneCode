using System.Text;

namespace KitsuneCode.Core.Text;

/// <summary>Encodings by name or code page, with the code-page encodings (windows-1252, Shift-JIS, the OEM page) registered before the first lookup.</summary>
public static class LegacyEncodings
{
    static LegacyEncodings() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <exception cref="ArgumentException">There is no such encoding.</exception>
    public static Encoding Get(string name) => Encoding.GetEncoding(name);

    public static Encoding Get(int codePage) => Encoding.GetEncoding(codePage);
}
