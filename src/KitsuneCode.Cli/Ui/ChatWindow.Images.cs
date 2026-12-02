using System.Text.RegularExpressions;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Cli.Ui;

/// <content>Images attached to the next message: pasted from the clipboard (Ctrl+V or Alt+V), dropped on the terminal, or named with <c>@path</c>.</content>
internal sealed partial class ChatWindow
{
    private const string NoVision = "This model can't see images, so no image is attached. /model switches model.";

    private static readonly Regex Marker = new(@"\[image (\d+)\]", RegexOptions.Compiled);
    private static readonly Regex MarkerBeforeCaret = new(@"\[image \d+\] ?$", RegexOptions.Compiled);
    private static readonly Regex AtPath = new(@"(?<![\w@])@(?:""([^""]+)""|(\S+))", RegexOptions.Compiled);
    private static readonly Regex PastedPath = new(@"""([^""]+)""|'([^']+)'|(\S+)", RegexOptions.Compiled);

    /// <summary>Images pasted since the last message; marker <c>[image N]</c> in the input stands for item N.</summary>
    private readonly List<ToolImage> _pendingImages = [];

    /// <summary>Where the clipboard's image comes from; tests replace it.</summary>
    public IClipboardImageSource ClipboardImages { get; set; } = new WindowsClipboardImages();

    /// <summary>Attaches the clipboard's image, if there is one: a marker goes into the input box.</summary>
    public async Task PasteImageAsync()
    {
        await _host.Session!.LoadedModelLookup;
        if (!_host.Session!.Vision)
        {
            _app.Invoke(() => Notice(NoVision));
            return;
        }
        byte[]? png;
        try
        {
            png = await ClipboardImages.ReadPngAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            // Nobody awaits this task, so a failure would otherwise vanish.
            _app.Invoke(() => Notice($"Could not read the clipboard: {e.Message}", error: true));
            return;
        }
        _app.Invoke(() =>
        {
            if (png is null)
            {
                bool unsupported = ClipboardImages is WindowsClipboardImages && !OperatingSystem.IsWindows();
                Notice(unsupported ? "Pasting an image from the clipboard only works on Windows; attach one with @path instead." : "There is no image on the clipboard.");
                return;
            }
            var image = ToolImage.Save(png, "image/png", _host.Session!.LogDir, "paste-" + Ids.New(), 1);
            _pendingImages.Add(image);
            Insert($"[image {_pendingImages.Count}] ");
        });
    }

    /// <summary>
    /// A paste from the terminal. One with no text may be an image on the clipboard; one that is only image file paths is what
    /// the terminal pastes for image files dropped on it, and attaches them.
    /// </summary>
    public void TerminalPaste(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            _ = PasteImageAsync();
        }
        else if (DroppedImages(text) is { } files)
        {
            _ = AttachDroppedImagesAsync(text, files);
        }
        else
        {
            Insert(text);
        }
    }

    /// <summary>
    /// A queued message that goes back into the box: its pasted images return to the pending list under new marker numbers,
    /// and a marker with no image left is dropped, so no marker can later match a different image.
    /// </summary>
    internal string RestoreImages(AgentSession.QueuedMessage queued)
    {
        var images = queued.Images ?? [];
        var numbers = new Dictionary<int, int>();
        return Marker.Replace(queued.Text, m =>
        {
            int old = int.Parse(m.Groups[1].Value);
            if (numbers.TryGetValue(old, out int known))
            {
                return $"[image {known}]";
            }

            if (numbers.Count >= images.Count)
            {
                return string.Empty;
            }

            _pendingImages.Add(images[numbers.Count]);
            return $"[image {numbers[old] = _pendingImages.Count}]";
        });
    }

    /// <summary>
    /// The images that go with <paramref name="text"/>: the pasted ones whose marker is still in it, and the image files
    /// it names with <c>@path</c>. Models that can't see images get a notice for those and none are attached.
    /// </summary>
    internal IReadOnlyList<ToolImage> CollectImages(string text, AgentSession session, bool fromInputBox = true)
    {
        var images = new List<ToolImage>();

        // Text that didn't come from the box (kc send) has none of the user's markers and must not use up their pasted images.
        if (fromInputBox)
        {
            foreach (Match m in Marker.Matches(text))
            {
                if (int.Parse(m.Groups[1].Value) is var n && n >= 1 && n <= _pendingImages.Count && !images.Contains(_pendingImages[n - 1]))
                {
                    images.Add(_pendingImages[n - 1]);
                }
            }

            _pendingImages.Clear();
        }

        // A message from outside (the control pipe) can name a file on this machine, but it does not attach it.
        foreach (Match m in AtPath.Matches(fromInputBox ? text : string.Empty))
        {
            string name = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).TrimEnd(',', '.', ';', ':', ')', '!', '?');
            if (ReadTool.ImageMimeType(name) is not { } mime)
            {
                continue;
            }

            string path;
            try
            {
                path = ToolPaths.Resolve(name, session.WorkingFolder);
            }
            catch (ArgumentException)
            {
                continue;
            }
            if (!File.Exists(path))
            {
                continue;
            }

            if (!session.Vision)
            {
                Notice(NoVision);
                break;
            }
            try
            {
                images.Add(ToolImage.Save(File.ReadAllBytes(path), mime, session.LogDir, "file-" + Ids.New(), 1));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Notice($"Can't read {name}: {e.Message}", error: true);
            }
        }
        return images;
    }

    /// <summary>The image files a paste names, each a full path, quoted (either quote) when it has spaces; null when the paste is anything else.</summary>
    private static List<(string Path, string Mime)>? DroppedImages(string text)
    {
        var files = new List<(string Path, string Mime)>();
        foreach (Match m in PastedPath.Matches(text))
        {
            string path = m.Groups.Values.Skip(1).First(g => g.Success).Value;
            if (!Path.IsPathFullyQualified(path) || ReadTool.ImageMimeType(path) is not { } mime || !File.Exists(path))
            {
                return null;
            }

            files.Add((path, mime));
        }
        return files.Count > 0 ? files : null;
    }

    /// <summary>Attaches dropped image files with a marker each; for a model that can't see images the paths go in as text.</summary>
    private async Task AttachDroppedImagesAsync(string text, List<(string Path, string Mime)> files)
    {
        await _host.Session!.LoadedModelLookup;
        _app.Invoke(() =>
        {
            var session = _host.Session!;
            if (!session.Vision)
            {
                Insert(text);
                Notice(NoVision);
                return;
            }
            foreach (var (path, mime) in files)
            {
                try
                {
                    _pendingImages.Add(ToolImage.Save(File.ReadAllBytes(path), mime, session.LogDir, "file-" + Ids.New(), 1));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Notice($"Can't read {path}: {e.Message}", error: true);
                    continue;
                }
                Insert($"[image {_pendingImages.Count}] ");
            }
        });
    }

    /// <summary>Backspace right after a marker removes the whole marker (and the space after it), which drops its image.</summary>
    private bool RemoveMarkerBeforeCaret()
    {
        string text = _input.Text;
        int caret = Math.Min(_input.CaretOffset, text.Length);
        if (MarkerBeforeCaret.Match(text[..caret]) is not { Success: true } marker)
        {
            return false;
        }

        _input.Text = text.Remove(marker.Index, marker.Length);
        _input.CaretOffset = marker.Index;
        return true;
    }
}
