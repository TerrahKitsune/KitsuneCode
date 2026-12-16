using System.Text;

namespace KitsuneCode.Core.Config;

/// <summary>Writes a file so that a crash or a second process never leaves half of it: the text goes to a file beside it, which then replaces it.</summary>
internal static class AtomicFile
{
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>Replaces <paramref name="path"/> (or creates it).</summary>
    public static void WriteAllText(string path, string text) => Write(path, text, overwrite: true, File.Create);

    /// <summary>Creates <paramref name="path"/> only if it does not exist; an <see cref="IOException"/> when it does.</summary>
    public static void CreateNew(string path, string text) => Write(path, text, overwrite: false, File.Create);

    /// <summary>
    /// Replaces <paramref name="path"/> (or creates it) with a secret: the file beside it is created readable by the current user only
    /// (<see cref="KeyFile"/>), so the permissions are never wider, not even for a moment.
    /// </summary>
    public static void WriteOwnerOnly(string path, string text) => Write(path, text, overwrite: true, KeyFile.CreateOwnerOnly);

    private static void Write(string path, string text, bool overwrite, Func<string, FileStream> create)
    {
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = create(temp))
            {
                stream.Write(Utf8.GetBytes(text));
            }

            File.Move(temp, path, overwrite);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }
}
