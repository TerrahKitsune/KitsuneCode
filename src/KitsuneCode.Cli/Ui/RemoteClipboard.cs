using System.Text;

namespace KitsuneCode.Cli.Ui;

/// <summary>
/// Copying over SSH: the machine's own clipboard is not the one the person sees, so the text goes to the terminal they
/// are sitting at with the OSC 52 escape sequence, which terminals such as Windows Terminal turn into a clipboard write.
/// </summary>
internal static class RemoteClipboard
{
    public static bool IsRemoteSession()
    {
        return Environment.GetEnvironmentVariable("SSH_CONNECTION") is { Length: > 0 }
            || Environment.GetEnvironmentVariable("SSH_TTY") is { Length: > 0 };
    }

    public static string Osc52(string text)
    {
        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        return $"\u001b]52;c;{encoded}\u0007";
    }
}
