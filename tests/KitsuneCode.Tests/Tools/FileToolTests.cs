using System.Text.Json;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Tests.Tools;

public sealed class FileToolTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FileReadTracker _tracker = new();

    private ToolContext Context => new() { SessionId = "s", WorkingFolder = _dir.Path, SessionLogDir = _dir.Combine("log"), CallId = "c" };

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Read_numbers_lines_and_pages()
    {
        _dir.File("a.txt", string.Join("\r\n", Enumerable.Range(1, 10).Select(i => $"line {i}")) + "\r\n");
        var read = new ReadTool(_tracker, 51200);

        var all = await Run(read, new { filePath = "a.txt" });
        Assert.StartsWith("1: line 1\n2: line 2\n", all.Output);
        Assert.EndsWith("(End of file - total 10 lines)", all.Output);

        var page = await Run(read, new { filePath = _dir.Combine("a.txt"), offset = 4, limit = 3 });
        Assert.Equal("4: line 4\n5: line 5\n6: line 6\n\n(Showing lines 4-6 of 10. Use offset=7 to read more.)", page.Output);

        Assert.True((await Run(read, new { filePath = "a.txt", offset = 11 })).IsError);
        Assert.StartsWith("File not found", (await Run(read, new { filePath = "missing.txt" })).Output);
    }

    [Theory]
    [InlineData("utf8", 0)]
    [InlineData("utf16le", 1)]
    [InlineData("utf16be", 2)]
    [InlineData("utf32le", 3)]
    public async Task Read_decodes_a_file_with_a_byte_order_mark_as_text(string name, int kind)
    {
        var encoding = kind switch
        {
            0 => new System.Text.UTF8Encoding(true),
            1 => (System.Text.Encoding)new System.Text.UnicodeEncoding(false, true),
            2 => new System.Text.UnicodeEncoding(true, true),
            _ => new System.Text.UTF32Encoding(false, true),
        };
        byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes("first é\r\nsecond\r\n")];
        File.WriteAllBytes(_dir.Combine(name + ".log"), bytes);
        var result = await Run(new ReadTool(_tracker, 51200), new { filePath = name + ".log" });
        Assert.False(result.IsError, result.Output);
        Assert.StartsWith("1: first é\n2: second", result.Output);
    }

    [Fact]
    public async Task Read_caps_long_lines_bytes_and_refuses_binary()
    {
        _dir.File("long.txt", new string('x', 2500) + "\nshort\n");
        var read = new ReadTool(_tracker, 51200);
        Assert.StartsWith("1: " + new string('x', 2000) + "...\n2: short", (await Run(read, new { filePath = "long.txt" })).Output);

        _dir.File("many.txt", string.Join("\n", Enumerable.Range(1, 100).Select(_ => new string('y', 100))));
        var capped = await Run(new ReadTool(_tracker, 1000), new { filePath = "many.txt" });
        Assert.Contains("Use offset=10 to read more", capped.Output);

        File.WriteAllBytes(_dir.Combine("bin.dat"), [1, 2, 0, 3]);
        Assert.StartsWith("Cannot read binary file", (await Run(read, new { filePath = "bin.dat" })).Output);
    }

    [Fact]
    public async Task Read_lists_a_directory()
    {
        _dir.File("sub/x.txt", "x");
        _dir.File("b.txt", "b");
        var listing = await Run(new ReadTool(_tracker, 51200), new { filePath = _dir.Path });
        Assert.Equal("b.txt\nsub/", listing.Output);
    }

    [Fact]
    public async Task Edit_requires_a_unique_match_unless_replaceAll()
    {
        string path = _dir.File("e.cs", "var a = 1;\nvar b = a;\n");
        var edit = new EditTool(_tracker);

        Assert.StartsWith("You must read", (await Run(edit, new { filePath = path, oldString = "a", newString = "c" })).Output);
        await Run(new ReadTool(_tracker, 51200), new { filePath = path });

        Assert.Equal("oldString not found in content", (await Run(edit, new { filePath = path, oldString = "zzz", newString = "y" })).Output);
        Assert.StartsWith("Found multiple matches", (await Run(edit, new { filePath = path, oldString = "a", newString = "c" })).Output);

        var once = await Run(edit, new { filePath = path, oldString = "var b", newString = "var bb" });
        Assert.False(once.IsError);
        var all = await Run(edit, new { filePath = path, oldString = " a", newString = " x", replaceAll = true });
        Assert.Contains("replaced 2 occurrences", all.Output);
        Assert.Equal("var x = 1;\nvar bb = x;\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task Edit_keeps_crlf_and_notices_outside_changes()
    {
        string path = _dir.File("w.txt", "one\r\ntwo\r\nthree\r\n");
        await Run(new ReadTool(_tracker, 51200), new { filePath = path });
        var edit = new EditTool(_tracker);
        Assert.False((await Run(edit, new { filePath = path, oldString = "one\ntwo", newString = "1\n2" })).IsError);
        Assert.Equal("1\r\n2\r\nthree\r\n", File.ReadAllText(path));

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        Assert.Contains("has changed since it was last read", (await Run(edit, new { filePath = path, oldString = "three", newString = "3" })).Output);
    }

    [Theory]
    [InlineData("one\r\ntwo\r\n", "x\ny", "x\r\ny\r\ntwo\r\n")]
    [InlineData("one\ntwo\n", "x\r\ny", "x\ny\ntwo\n")]
    public async Task Edit_of_one_line_into_several_keeps_the_line_endings_of_the_file(string before, string newString, string after)
    {
        string path = _dir.File("lines.txt", before);
        await Run(new ReadTool(_tracker, 51200), new { filePath = path });

        Assert.False((await Run(new EditTool(_tracker), new { filePath = path, oldString = "one", newString })).IsError);

        Assert.Equal(after, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("one", "x\ny", "x\r\ny\r\ntwo\nthree")]
    [InlineData("two", "x\r\ny", "one\r\nx\ny\nthree")]
    [InlineData("three", "x\r\ny", "one\r\ntwo\nx\ny")]
    [InlineData("one\ntwo", "x\ny\nz", "x\r\ny\r\nz\nthree")]
    public async Task Edit_in_a_file_with_both_line_endings_writes_the_one_of_the_lines_it_changes(string oldString, string newString, string after)
    {
        string path = _dir.File("mixed.txt", "one\r\ntwo\nthree");
        await Run(new ReadTool(_tracker, 51200), new { filePath = path });

        Assert.False((await Run(new EditTool(_tracker), new { filePath = path, oldString, newString })).IsError);

        Assert.Equal(after, File.ReadAllText(path));
    }

    [Fact]
    public async Task Edit_with_empty_oldString_creates_a_file()
    {
        var result = await Run(new EditTool(_tracker), new { filePath = "new/n.txt", oldString = string.Empty, newString = "hello" });
        Assert.False(result.IsError);
        Assert.Equal("hello", File.ReadAllText(_dir.Combine("new", "n.txt")));
    }

    [Fact]
    public async Task Write_creates_and_overwrites_only_after_read()
    {
        var write = new WriteTool(_tracker);
        Assert.StartsWith("Created", (await Run(write, new { filePath = "w/x.txt", content = "1" })).Output);
        Assert.StartsWith("Wrote", (await Run(write, new { filePath = "w/x.txt", content = "2" })).Output); // it wrote it, so it knows it
        _dir.File("other.txt", "keep");
        Assert.True((await Run(write, new { filePath = "other.txt", content = "lost" })).IsError);
        Assert.Equal("keep", File.ReadAllText(_dir.Combine("other.txt")));
    }

    [Fact]
    public async Task Missing_arguments_are_reported()
    {
        await Assert.ThrowsAsync<ToolArgumentException>(() => Run(new WriteTool(_tracker), new { filePath = "x" }));
    }

    [Fact]
    public async Task List_shows_a_tree_and_skips_ignored_folders()
    {
        OnlyOn.Windows();
        _dir.File("src/app.cs", string.Empty);
        _dir.File("src/sub/deep.cs", string.Empty);
        _dir.File("bin/out.dll", string.Empty);
        _dir.File("readme.md", string.Empty);
        _dir.File("skip/me.txt", string.Empty);
        var listing = await Run(new ListTool(), new { ignore = new[] { "skip/" } });
        Assert.Equal($"{_dir.Path}\\\n  src/\n    sub/\n      deep.cs\n    app.cs\n  readme.md\n\n(Skipped folders: bin. Name one in the pattern or path to include it.)", listing.Output);
    }

    [Fact]
    public async Task Glob_and_grep_search_a_skipped_folder_that_the_pattern_or_path_names_and_otherwise_say_what_they_skipped()
    {
        _dir.File("app/public/vendor/marked.min.js", "marked");
        _dir.File("app/public/vendor/purify.min.js", "purify");
        _dir.File("app/public/main.js", "marked");

        string named = (await Run(new GlobTool(), new { pattern = "app/public/vendor/*.js" })).Output;
        Assert.Equal(["marked.min.js", "purify.min.js"], named.Split('\n').Select(Path.GetFileName).Order());
        Assert.DoesNotContain("Skipped", named);

        string byPath = (await Run(new GlobTool(), new { pattern = "*.js", path = _dir.Combine("app", "public", "vendor") })).Output;
        Assert.Equal(["marked.min.js", "purify.min.js"], byPath.Split('\n').Select(Path.GetFileName).Order());

        string unnamed = (await Run(new GlobTool(), new { pattern = "**/*.js" })).Output;
        Assert.Equal(["main.js"], unnamed.Split('\n')[..1].Select(Path.GetFileName));
        Assert.EndsWith("(Skipped folders: vendor. Name one in the pattern or path to include it.)", unnamed);
        Assert.Equal("No files found\n\n(Skipped folders: vendor. Name one in the pattern or path to include it.)",
            (await Run(new GlobTool(), new { pattern = "**/*.css" })).Output);

        var grepByPath = (await Run(new GrepTool(), new { pattern = "purify", path = _dir.Combine("app", "public", "vendor") })).Output;
        Assert.Contains("purify.min.js", grepByPath);
        var grepOther = (await Run(new GrepTool(), new { pattern = "purify" })).Output;
        Assert.Equal("No files found\n\n(Skipped folders: vendor. Name one in the pattern or path to include it.)", grepOther);
    }

    [Fact]
    public void Git_Bash_tmp_resolves_to_the_windows_temp_folder_for_the_file_tools()
    {
        OnlyOn.Windows();
        Assert.Equal(Path.Combine(Path.GetTempPath(), "image_files_final.txt"), ToolPaths.Resolve("/tmp/image_files_final.txt", _dir.Path));
        Assert.Equal(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), ToolPaths.Resolve("/tmp", _dir.Path).TrimEnd(Path.DirectorySeparatorChar));
    }

    [Fact]
    public async Task Glob_matches_at_any_depth_and_with_folders()
    {
        _dir.File("a.cs", string.Empty);
        _dir.File("src/b.cs", string.Empty);
        _dir.File("src/c.txt", string.Empty);
        var any = (await Run(new GlobTool(), new { pattern = "*.cs" })).Output.Split('\n').Select(Path.GetFileName).Order();
        Assert.Equal(["a.cs", "b.cs"], any);
        Assert.Equal(_dir.Combine("src", "c.txt"), (await Run(new GlobTool(), new { pattern = "src/*.{txt,md}" })).Output);
        Assert.Equal("No files found", (await Run(new GlobTool(), new { pattern = "**/*.py" })).Output);
    }

    [Fact]
    public async Task Grep_finds_lines_and_filters_by_include()
    {
        _dir.File("a.cs", "class A\n{\n  void Log() {}\n}\n");
        _dir.File("b.txt", "Log here\n");
        var result = await Run(new GrepTool(), new { pattern = @"void\s+Log", include = "*.cs" });
        Assert.Equal($"Found 1 matches\n\n{_dir.Combine("a.cs")}:\n  Line 3:   void Log() {{}}", result.Output);
        Assert.StartsWith("Invalid regex", (await Run(new GrepTool(), new { pattern = "(" })).Output);
    }

    [Theory]
    [InlineData("*.cs", "src/a/b.cs", true)]
    [InlineData("src/*.cs", "src/a/b.cs", false)]
    [InlineData("src/**/*.cs", "src/b.cs", true)]
    [InlineData("**/test?.{js,ts}", "x/y/test1.ts", true)]
    [InlineData("[ab].txt", "c.txt", false)]
    [InlineData("*.CS", "x.cs", true)]
    public void Globs(string pattern, string path, bool match) => Assert.Equal(match, ToolPaths.Glob(pattern).IsMatch(path));

    [Fact]
    public void Paths_resolve_relative_and_git_bash_forms()
    {
        OnlyOn.Windows();
        Assert.Equal(_dir.Combine("x", "y.txt"), ToolPaths.Resolve("x/y.txt", _dir.Path));
        Assert.Equal(@"C:\Users\a.txt", ToolPaths.Resolve("/c/Users/a.txt", _dir.Path));
        Assert.True(ToolPaths.IsInside(_dir.Combine("x"), _dir.Path.ToUpperInvariant()));
        Assert.False(ToolPaths.IsInside(_dir.Path + "-other", _dir.Path));
        string root = Path.GetPathRoot(_dir.Path)!;
        Assert.True(ToolPaths.IsInside(_dir.Path, root));
        Assert.True(ToolPaths.IsInside(root, root));
    }

    [Theory]
    [InlineData("../../evil", ".._.._evil")]
    [InlineData(@"..\x", ".._x")]
    [InlineData("..", "_")]
    [InlineData("a/b:c", "a_b_c")]
    [InlineData("toolu_01AbC", "toolu_01AbC")]
    public void Provider_ids_become_one_safe_file_name(string id, string expected) => Assert.Equal(expected, ToolPaths.SafeFileName(id));

    [Fact]
    public async Task Edit_and_write_keep_the_files_encoding()
    {
        var utf16 = new System.Text.UnicodeEncoding(false, true);
        string wide = _dir.Combine("wide.txt");
        File.WriteAllText(wide, "één\r\ntwo\r\n", utf16);
        string bom = _dir.Combine("bom.txt");
        File.WriteAllText(bom, "one\n", new System.Text.UTF8Encoding(true));
        foreach (var path in new[] { wide, bom })
        {
            await Run(new ReadTool(_tracker, 51200), new { filePath = path });
        }

        Assert.False((await Run(new EditTool(_tracker), new { filePath = wide, oldString = "two", newString = "twee" })).IsError);
        Assert.Equal([0xFF, 0xFE], File.ReadAllBytes(wide)[..2]);
        Assert.Equal("één\r\ntwee\r\n", File.ReadAllText(wide, utf16));

        Assert.False((await Run(new WriteTool(_tracker), new { filePath = bom, content = "two\n" })).IsError);
        Assert.Equal([0xEF, 0xBB, 0xBF, (byte)'t'], File.ReadAllBytes(bom)[..4]);
    }

    [Fact]
    public async Task Edit_refuses_a_file_that_is_not_utf8()
    {
        string path = _dir.Combine("ansi.txt");
        File.WriteAllBytes(path, [(byte)'c', (byte)'a', (byte)'f', 0xE9, (byte)'\n']); // "café" in Windows-1252
        await Run(new ReadTool(_tracker, 51200), new { filePath = path });
        var result = await Run(new EditTool(_tracker), new { filePath = path, oldString = "caf", newString = "bar" });
        Assert.True(result.IsError);
        Assert.Equal([(byte)'c', (byte)'a', (byte)'f', 0xE9, (byte)'\n'], File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Read_pages_a_large_file_by_its_line_count_without_the_rest_of_it_in_the_answer()
    {
        _dir.File("big.log", string.Join("\n", Enumerable.Range(1, 200_000).Select(i => $"entry {i}")) + "\n");

        var page = await Run(new ReadTool(_tracker, 51200), new { filePath = "big.log", offset = 150_000, limit = 3 });

        Assert.Equal("150000: entry 150000\n150001: entry 150001\n150002: entry 150002\n\n(Showing lines 150000-150002 of 200000. Use offset=150003 to read more.)", page.Output);
    }

    [Fact]
    public async Task Read_gives_the_size_of_an_image_over_the_limit_from_its_start_alone()
    {
        string path = _dir.Combine("huge.png");
        using (var file = File.Create(path))
        {
            byte[] header = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0x03, 0xE8, 0, 0, 0x02, 0x58];
            file.Write(header);
            file.SetLength(ToolImage.MaxSendBytes + 1024);
        }

        var result = await Run(new ReadTool(_tracker, 51200), new { filePath = "huge.png" });

        Assert.Contains("is over the 5 MB limit", result.Output);
        Assert.Equal((1000, 600), (result.Images.Single().Width, result.Images.Single().Height));
    }

    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

    private Task<ToolResult> Run(ITool tool, object args) => tool.ExecuteAsync(Args(args), Context, CancellationToken.None);
}
