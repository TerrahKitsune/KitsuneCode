using System.Text;
using System.Text.RegularExpressions;

namespace KitsuneCode.Core.Tools.BuiltIn;

/// <summary>Path handling shared by the file tools.</summary>
public static partial class ToolPaths
{
    /// <summary>Folders the search tools skip, as opencode's list tool does.</summary>
    public static readonly HashSet<string> IgnoredFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "__pycache__", ".git", "dist", "build", "target", "vendor", "bin", "obj", ".idea", ".vscode",
        ".zig-cache", "zig-out", ".coverage", "coverage", "tmp", "temp", ".cache", "cache", "logs", ".venv", "venv", "env", ".vs",
    };

    /// <summary>Paths are case-insensitive on Windows and case-sensitive elsewhere.</summary>
    public static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Makes a tool's path argument absolute: relative paths are taken from the working folder, and Git Bash style
    /// <c>/c/Users/…</c> becomes <c>C:\Users\…</c>.
    /// </summary>
    public static string Resolve(string path, string workingFolder)
    {
        path = path.Trim();

        // C:file means the current folder of drive C of this process, which is nothing the model or the user can see.
        if (OperatingSystem.IsWindows() && DriveRelative().IsMatch(path))
        {
            throw new ArgumentException($"{path} is relative to a drive's current folder; write C:\\file or a path from the working folder.");
        }

        if (OperatingSystem.IsWindows() && MsysDrive().Match(path) is { Success: true } m)
        {
            path = $"{char.ToUpperInvariant(m.Groups[1].Value[0])}:\\{m.Groups[2].Value}";
        }

        // Git Bash's /tmp is the Windows temp folder; a file written there by a command is read back through the same name.
        else if (OperatingSystem.IsWindows() && MsysTmp().IsMatch(path))
        {
            path = Path.GetTempPath() + path[4..].TrimStart('/');
        }

        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(workingFolder, path));
    }

    /// <summary>
    /// A provider-supplied id made safe as one file name: no separators, no other invalid characters, never "." or "..".
    /// </summary>
    public static string SafeFileName(string name)
    {
        // Windows' rules everywhere, so a log folder copied between systems keeps working.
        char[] invalid = [.. Path.GetInvalidFileNameChars(), '\\', ':'];
        string safe = string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c)).Trim().TrimEnd('.');
        return safe.Length == 0 || safe.All(c => c == '.') ? "_" : safe;
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or under it, after following links.</summary>
    public static bool IsInside(string path, string folder)
    {
        if (RealPath(path) is not { } real || RealPath(folder) is not { } realFolder)
        {
            return false;
        }

        string full = Path.TrimEndingDirectorySeparator(real);
        string root = Path.TrimEndingDirectorySeparator(realFolder);

        // A drive root keeps its separator ("C:\"), so it is the prefix as it is.
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var comparison = PathComparison;
        return full.Equals(root, comparison) || full.StartsWith(prefix, comparison);
    }

    /// <summary>
    /// Whether the path is in a <c>.git</c> folder (or is the <c>.git</c> file of a worktree), by the name it is given with or by the one it has
    /// once links and short names are followed: a junction to <c>.git</c> and <c>GIT~1</c> are the same folder.
    /// </summary>
    public static bool IsInGitFolder(string path)
    {
        if (HasGitSegment(path))
        {
            return true;
        }

        return RealPath(path) is { } real && HasGitSegment(real);
    }

    /// <summary>
    /// The full path with every junction, symbolic link or short name along it resolved, as far as the path exists; null when a link on it can't be resolved
    /// (a loop, an unreadable target), which is not a path anyone can say is inside a folder.
    /// </summary>
    public static string? RealPath(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (root is null)
        {
            return full;
        }

        string current = root;
        var parts = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string next = Path.Combine(current, parts[i]);
            FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (!info.Exists)
            {
                return Path.Combine([next, .. parts[(i + 1)..]]);
            }

            next = LongName(next);
            try
            {
                if (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                {
                    next = target.FullName;
                }
            }
            catch (IOException)
            {
                return null;
            }
            current = next;
        }
        return current;
    }

    /// <summary>The line that tells the model which folders a search left out, or empty when it left none out.</summary>
    public static string SkippedNote(IEnumerable<string> skipped)
    {
        var names = skipped.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count == 0 ? string.Empty : $"\n\n(Skipped folders: {string.Join(", ", names)}. Name one in the pattern or path to include it.)";
    }

    /// <summary>
    /// Files under <paramref name="root"/>, skipping <see cref="IgnoredFolders"/> (except those <paramref name="named"/>) and unreadable
    /// folders. The names of the skipped folders are added to <paramref name="skipped"/> as the walk meets them.
    /// </summary>
    public static IEnumerable<string> Files(string root, Func<string, bool>? skipFolder = null, NamedFolders? named = null, ICollection<string>? skipped = null, CancellationToken cancellationToken = default)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string dir = pending.Pop();
            IEnumerable<string> files, dirs;
            try
            {
                files = Directory.EnumerateFiles(dir, "*", options).ToList();
                dirs = Directory.EnumerateDirectories(dir, "*", options).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var file in files)
            {
                yield return file;
            }

            foreach (var sub in dirs.Reverse())
            {
                string name = Path.GetFileName(sub);
                if (IgnoredFolders.Contains(name) && named?.Includes(Relative(root, sub), name) != true)
                {
                    skipped?.Add(name);
                }
                else if (skipFolder?.Invoke(sub) != true)
                {
                    pending.Push(sub);
                }
            }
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
        if (pattern.StartsWith("./"))
        {
            pattern = pattern[2..];
        }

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
                case '*':
                    regex.Append("[^/]*");
                    break;
                case '?':
                    regex.Append("[^/]");
                    break;
                case '{':
                    braces++;
                    regex.Append("(?:");
                    break;
                case '}' when braces > 0:
                    braces--;
                    regex.Append(')');
                    break;
                case ',' when braces > 0:
                    regex.Append('|');
                    break;
                case '[':
                    int close = pattern.IndexOf(']', i + 1);
                    if (close < 0)
                    {
                        regex.Append(@"\[");
                        break;
                    }
                    string set = pattern[(i + 1)..close].Replace(@"\", @"\\");
                    regex.Append('[').Append(set.StartsWith('!') ? "^" + set[1..] : set).Append(']'); // only a leading ! negates
                    i = close;
                    break;
                default:
                    regex.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }
        return new Regex(regex.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    }

    /// <summary>Whether the first bytes look like a binary file.</summary>
    public static bool LooksBinary(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var buffer = new byte[8000];
            int read = stream.Read(buffer, 0, buffer.Length);
            var start = buffer.AsSpan(0, read);

            // UTF-16 and UTF-32 text is full of zero bytes; its byte order mark says it is text.
            if (start.StartsWith((byte[])[0xFF, 0xFE]) || start.StartsWith((byte[])[0xFE, 0xFF]) || start.StartsWith((byte[])[0x00, 0x00, 0xFE, 0xFF]))
            {
                return false;
            }

            return start.Contains((byte)0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool HasGitSegment(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(segment => segment.Equals(".git", PathComparison));

    /// <summary>The existing path with an 8.3 short name in it written out; the path as given when Windows can't say.</summary>
    private static string LongName(string path)
    {
        if (!OperatingSystem.IsWindows() || !path.Contains('~'))
        {
            return path;
        }

        var buffer = new char[1024];
        uint length = Processes.NativeMethods.GetLongPathName(path, buffer, (uint)buffer.Length);
        return length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : path;
    }

    [GeneratedRegex(@"^[A-Za-z]:(?![\\/])")]
    private static partial Regex DriveRelative();

    [GeneratedRegex("^/tmp(?:/|$)")]
    private static partial Regex MsysTmp();

    [GeneratedRegex("^/([a-zA-Z])/(.*)$")]
    private static partial Regex MsysDrive();

    /// <summary>
    /// The skipped folders a search was told to include by name in its glob patterns: <c>public/vendor/*.js</c> names the <c>vendor</c> of <c>public</c>,
    /// <c>**/vendor/**</c> and <c>vendor</c> name it at any depth. Where the search starts is its own business: a project that lives under a folder
    /// called <c>build</c> does not make every <c>build</c> in it searched.
    /// </summary>
    public sealed class NamedFolders
    {
        private readonly HashSet<string> _anywhere = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _anchored = new(StringComparer.OrdinalIgnoreCase);

        public static NamedFolders From(params string?[] patterns)
        {
            var named = new NamedFolders();
            foreach (var pattern in patterns)
            {
                var segments = (pattern ?? string.Empty).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => s != ".").ToList();
                bool anchored = segments.Count > 1;
                var prefix = new List<string>();
                foreach (var segment in segments)
                {
                    if (segment == "**" || segment.AsSpan().IndexOfAny("*?[{") >= 0)
                    {
                        anchored = false;
                        continue;
                    }
                    if (IgnoredFolders.Contains(segment))
                    {
                        if (anchored)
                        {
                            named._anchored.Add(string.Join('/', prefix.Append(segment)));
                        }
                        else
                        {
                            named._anywhere.Add(segment);
                        }
                    }
                    prefix.Add(segment);
                }
            }
            return named;
        }

        /// <summary>Whether the folder with this path from the search root (forward slashes) and this name was named.</summary>
        public bool Includes(string relativePath, string name) => _anywhere.Contains(name) || _anchored.Contains(relativePath);
    }
}
