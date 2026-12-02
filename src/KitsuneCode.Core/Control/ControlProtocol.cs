using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace KitsuneCode.Core.Control;

/// <summary>
/// The control pipe: <c>kitsunecode-&lt;session id&gt;</c>, current user only, JSON lines, one request per connection.
/// A request is <c>{"cmd":…,…}</c>, one of status, send, wait, cancel, pending, answer, agent, model, effort, command (a console command: <c>name</c> and <c>argument</c>; replies with the status, the result text and for undo the prompt and changed files), end and events; every reply starts with
/// <c>{"ok":true|false,…}</c> (<c>"error"</c> when false). After the <c>events</c> reply the connection carries one
/// <see cref="RunEventJson"/> line per event until either side closes it.
/// </summary>
internal static class ControlProtocol
{
    public const int Version = 1;

    public static readonly UTF8Encoding Utf8 = new(false);

    public static string PipeName(string sessionId) => "kitsunecode-" + sessionId;

    public static StreamWriter Writer(Stream stream) => new(stream, Utf8, 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

    public static StreamReader Reader(Stream stream) => new(stream, Utf8, false, 4096, leaveOpen: true);

    public static JsonObject Ok(JsonObject? fields = null)
    {
        var reply = new JsonObject { ["ok"] = true, ["formatVersion"] = Version };
        foreach (var (name, value) in fields ?? [])
        {
            reply[name] = value?.DeepClone();
        }
        return reply;
    }

    public static JsonObject Error(string message) => new() { ["ok"] = false, ["formatVersion"] = Version, ["error"] = message };

    /// <summary>Opens the pipe. Whatever stops that (a name too long, a name someone else holds, no permission) is an <see cref="IOException"/>.</summary>
    public static NamedPipeServerStream CreateServer(string sessionId)
    {
        try
        {
            return new(
                PipeName(sessionId),
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            throw new IOException($"The control pipe of session {sessionId} could not be created: {e.Message}", e);
        }
    }
}
