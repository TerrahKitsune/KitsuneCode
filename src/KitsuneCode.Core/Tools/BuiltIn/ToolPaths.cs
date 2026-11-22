using System.Text;
using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>Path handling shared by the file tools.</summary>
public static partial class ToolPaths
{
    /// <summary>
    /// Makes a tool's path argument absolute: relative paths are taken from the working folder, and Git Bash style
    /// <c>/c/Users/…</c> becomes <c>C:\Users\…</c>.
    /// </summary>
    public static string Resolve(string path, string workingFolder)
    {
        path = path.Trim();
        if (MsysDrive().Match(path) is { Success: true } m)
            path = $"{char.ToUpperInvariant(m.Groups[1].Value[0])}:\\{m.Groups[2].Value}";
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(workingFolder, path));
    }

    public static bool IsInside(string path, string folder)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return full.Equals(root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Folders the search tools skip, as opencode's list tool does.</summary>
    public static readonly HashSet<string> IgnoredFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "__pycache__", ".git", "dist", "build", "target", "vendor", "bin", "obj", ".idea", ".vscode",
        ".zig-cache", "zig-out", ".coverage", "coverage", "tmp", "temp", ".cache", "cache", "logs", ".venv", "venv", "env", ".vs",
    };

    /// <summary>Files under <paramref name="root"/>, skipping <see cref="IgnoredFolders"/> and unreadable folders.</summary>
    public static IEnumerable<string> Files(string root, Func<string, bool>? skipFolder = null)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        while (pending.Count > 0)
        {
            string dir = pending.Pop();
            IEnumerable<string> files, dirs;
            try
            {
                files = Directory.EnumerateFiles(dir, "*", options).ToList();
                dirs = Directory.EnumerateDirectories(dir, "*", options).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files) yield return file;
            foreach (var sub in dirs.Reverse())
                if (!IgnoredFolders.Contains(Path.GetFileName(sub)) && skipFolder?.Invoke(sub) != true) pending.Push(sub);
        }
    }

    /// <summary>A path relative to <paramref name="root"/> with forward slashes, as glob patterns see it.</summary>
    public static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    /// <summary>
    /// A glob as a regex: <c>**</c> crosses folders, <c>*</c> and <c>?</c> don't, <c>{a,b}</c> and <c>[abc]</c> work.
    /// A pattern without <c>/</c> matches the file name at any depth, as ripgrep's globs do. Case-insensitive.
    /// </summary>
    public static Regex Glob(string pattern)
    {
        pattern = pattern.Replace('\\', '/');
        if (pattern.StartsWith("./")) pattern = pattern[2..];
        bool anyDepth = !pattern.Contains('/');
        var regex = new StringBuilder(anyDepth ? "^(?:.*/)?" : "^");
        int braces = 0;
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            switch (c)
            {
                case '*' when i + 1 < pattern.Length && pattern[i + 1] == '*':
                    bool slash = i + 2 < pattern.Length && pattern[i + 2] == '/';
                    regex.Append(slash ? "(?:.*/)?" : ".*");
                    i += slash ? 2 : 1;
                    break;
                case '*': regex.Append("[^/]*"); break;
                case '?': regex.Append("[^/]"); break;
                case '{': braces++; regex.Append("(?:"); break;
                case '}' when braces > 0: braces--; regex.Append(')'); break;
                case ',' when braces > 0: regex.Append('|'); break;
                case '[':
                    int close = pattern.IndexOf(']', i + 1);
                    if (close < 0) { regex.Append(@"\["); break; }
                    regex.Append('[').Append(pattern[(i + 1)..close].Replace("!", "^").Replace(@"\", @"\\")).Append(']');
                    i = close;
                    break;
                default: regex.Append(Regex.Escape(c.ToString())); break;
            }
        }
        return new Regex(regex.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>Whether the first bytes look like a binary file.</summary>
    public static bool LooksBinary(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var buffer = new byte[8000];
            int read = stream.Read(buffer, 0, buffer.Length);
            return buffer.AsSpan(0, read).Contains((byte)0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    [GeneratedRegex("^/([a-zA-Z])/(.*)$")]
    private static partial Regex MsysDrive();
}
