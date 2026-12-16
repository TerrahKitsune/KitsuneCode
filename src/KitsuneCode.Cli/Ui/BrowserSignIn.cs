using System.ComponentModel;
using System.Diagnostics;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Mcp;

namespace KitsuneCode.Cli.Ui;

/// <summary>
/// The window's sign-in for an MCP server: a notice in the transcript with the sign-in link, for when no browser can be opened here,
/// and the default browser opened at it. kc catches the redirect itself.
/// </summary>
internal sealed class BrowserSignIn(IRunEventSink events, Action<Uri> openBrowser) : IMcpSignIn
{
    public BrowserSignIn(IRunEventSink events)
        : this(events, OpenDefaultBrowser)
    {
    }

    public ValueTask<bool> OpenBrowserAsync(string server, Uri authorizationUri, CancellationToken cancellationToken)
    {
        events.Emit(new Notice($"{server}: sign in in your browser: {authorizationUri.AbsoluteUri}"));
        openBrowser(authorizationUri);
        return ValueTask.FromResult(true);
    }

    /// <summary>The system's default browser; where none can be started (over SSH), the link in the notice is the way in.</summary>
    private static void OpenDefaultBrowser(Uri uri)
    {
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            // The notice already shows the link.
        }
    }
}
