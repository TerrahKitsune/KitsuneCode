namespace KitsuneCode.Cli.Ui;

/// <summary>Reads an image from the system clipboard. Terminals only paste text, so the app asks Windows itself.</summary>
internal interface IClipboardImageSource
{
    /// <summary>The clipboard's image as PNG bytes; null when it holds no image or can't be read.</summary>
    Task<byte[]?> ReadPngAsync(CancellationToken cancellationToken);
}
