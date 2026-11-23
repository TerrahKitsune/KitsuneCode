using System.Text.RegularExpressions;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Cli.Ui;

/// <summary>Images attached to the next message: pasted from the clipboard (Ctrl+V or Alt+V) or named with <c>@path</c>.</summary>
sealed partial class ChatWindow
{
    static readonly Regex Marker = new(@"\[image (\d+)\]", RegexOptions.Compiled);
    static readonly Regex MarkerBeforeCaret = new(@"\[image \d+\] ?$", RegexOptions.Compiled);
    static readonly Regex AtPath = new(@"(?<![\w@])@(?:""([^""]+)""|(\S+))", RegexOptions.Compiled);

    /// <summary>Where the clipboard's image comes from; tests replace it.</summary>
    public IClipboardImageSource ClipboardImages { get; set; } = new WindowsClipboardImages();

    /// <summary>Images pasted since the last message; marker <c>[image N]</c> in the input stands for item N.</summary>
    readonly List<ToolImage> _pendingImages = [];

    const string NoVision = "This model can't see images, so no image is attached. /model switches model.";

    /// <summary>Attaches the clipboard's image, if there is one: a marker goes into the input box.</summary>
    public async Task PasteImageAsync()
    {
        await _host.Session!.LoadedModelLookup;
        if (!_host.Session!.Vision) { _app.Invoke(() => Notice(NoVision)); return; }
        var png = await ClipboardImages.ReadPngAsync(CancellationToken.None);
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

    /// <summary>Backspace right after a marker removes the whole marker (and the space after it), which drops its image.</summary>
    bool RemoveMarkerBeforeCaret()
    {
        string text = _input.Text;
        int caret = Math.Min(_input.CaretOffset, text.Length);
        if (MarkerBeforeCaret.Match(text[..caret]) is not { Success: true } marker) return false;
        _input.Text = text.Remove(marker.Index, marker.Length);
        _input.CaretOffset = marker.Index;
        return true;
    }

    /// <summary>
    /// The images that go with <paramref name="text"/>: the pasted ones whose marker is still in it, and the image files
    /// it names with <c>@path</c>. Models that can't see images get a notice for those and none are attached.
    /// </summary>
    IReadOnlyList<ToolImage> CollectImages(string text, AgentSession session)
    {
        var images = new List<ToolImage>();
        foreach (Match m in Marker.Matches(text))
            if (int.Parse(m.Groups[1].Value) is var n && n >= 1 && n <= _pendingImages.Count && !images.Contains(_pendingImages[n - 1]))
                images.Add(_pendingImages[n - 1]);
        _pendingImages.Clear();

        foreach (Match m in AtPath.Matches(text))
        {
            string name = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).TrimEnd(',', '.', ';', ':', ')', '!', '?');
            if (ReadTool.ImageMimeType(name) is not { } mime) continue;
            string path;
            try { path = ToolPaths.Resolve(name, session.WorkingFolder); }
            catch (ArgumentException) { continue; }
            if (!File.Exists(path)) continue;
            if (!session.Vision) { Notice(NoVision); break; }
            images.Add(ToolImage.Save(File.ReadAllBytes(path), mime, session.LogDir, "file-" + Ids.New(), 1));
        }
        return images;
    }
}
