using System.Text;

namespace KitsuneCode.Core.Config;

/// <summary>Writes a file so that a crash or a second process never leaves half of it: the text goes to a file beside it, which then replaces it.</summary>
internal static class AtomicFile
{
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>Replaces <paramref name="path"/> (or creates it).</summary>
    public static void WriteAllText(string path, string text)
    {
        string temp = TempBeside(path);
        try
        {
            File.WriteAllText(temp, text, Utf8);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    /// <summary>Creates <paramref name="path"/> only if it does not exist; an <see cref="IOException"/> when it does.</summary>
    public static void CreateNew(string path, string text)
    {
        string temp = TempBeside(path);
        try
        {
            File.WriteAllText(temp, text, Utf8);
            File.Move(temp, path, overwrite: false);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    private static string TempBeside(string path) => $"{path}.{Guid.NewGuid():N}.tmp";
}
