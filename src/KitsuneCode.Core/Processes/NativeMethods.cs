using System.Runtime.InteropServices;

namespace KitsuneCode.Core.Processes;

internal static partial class NativeMethods
{
    /// <summary>The system OEM code page, which a console the child gets with CreateNoWindow uses, and PowerShell 5.1 writes in.</summary>
    [LibraryImport("kernel32.dll")]
    internal static partial uint GetOEMCP();
}
