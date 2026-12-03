using System.Text.Encodings.Web;
using System.Text.Json;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Events;

namespace KitsuneCode.Cli.Headless;

/// <summary>Writes each run event as one JSON object per line. Notices go to stderr, which carries diagnostics only.</summary>
internal sealed class JsonLinesSink(TextWriter stdout, TextWriter stderr) : IRunEventSink
{
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Lock _gate = new();

    public void Emit(SessionEvent e)
    {
        lock (_gate)
        {
            if (e is Notice notice)
            {
                stderr.WriteLine(TerminalText.Clean(notice.Message));
                return;
            }
            stdout.WriteLine(RunEventJson.ToJson(e).ToJsonString(Options));
            stdout.Flush();
        }
    }
}
