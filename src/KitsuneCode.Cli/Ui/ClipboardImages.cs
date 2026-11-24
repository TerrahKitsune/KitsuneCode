using System.Diagnostics;

namespace KitsuneCode.Cli.Ui;

/// <summary>Reads an image from the system clipboard. Terminals only paste text, so the app asks Windows itself.</summary>
interface IClipboardImageSource
{
    /// <summary>The clipboard's image as PNG bytes; null when it holds no image or can't be read.</summary>
    Task<byte[]?> ReadPngAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The Windows clipboard through Windows PowerShell (its WinForms clipboard needs an STA thread, which a console app
/// doesn't have): the image is saved as a PNG in a temp file and read back.
/// </summary>
sealed class WindowsClipboardImages : IClipboardImageSource
{
    const int NoImageExitCode = 3;

    public async Task<byte[]?> ReadPngAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) return null;
        string file = Path.Combine(Path.GetTempPath(), $"kc-clipboard-{Guid.NewGuid():N}.png");
        string script =
            "Add-Type -AssemblyName System.Windows.Forms; Add-Type -AssemblyName System.Drawing; " +
            "$i = [System.Windows.Forms.Clipboard]::GetImage(); if ($null -eq $i) { exit " + NoImageExitCode + " }; " +
            "$i.Save('" + file.Replace("'", "''") + "', [System.Drawing.Imaging.ImageFormat]::Png); exit 0";
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-STA", "-Command", script }) start.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(start);
            if (process is null) return null;
            _ = process.StandardOutput.ReadToEndAsync(cancellationToken);
            _ = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                throw;
            }
            return process.ExitCode == 0 && File.Exists(file) ? await File.ReadAllBytesAsync(file, cancellationToken) : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or OperationCanceledException or IOException)
        {
            return null;
        }
        finally
        {
            try { File.Delete(file); } catch (IOException) { }
        }
    }
}
