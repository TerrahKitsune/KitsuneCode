using System.Runtime.InteropServices;

namespace KitsuneCode.Core.Processes;

internal static partial class NativeMethods
{
    /// <summary>The system OEM code page, which a console the child gets with CreateNoWindow uses, and PowerShell 5.1 writes in.</summary>
    [LibraryImport("kernel32.dll")]
    internal static partial uint GetOEMCP();

    /// <summary>Writes an existing path with its 8.3 short names (<c>GIT~1</c>) written out. Returns the length written, 0 on failure, or the size needed when the buffer is too small.</summary>
    [LibraryImport("kernel32.dll", EntryPoint = "GetLongPathNameW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint GetLongPathName(string path, [Out] char[] buffer, uint size);
}
