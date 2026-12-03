namespace KitsuneCode.Core.Events;

/// <summary>
/// A console command was carried out. Live only. <paramref name="LastSeq"/> is the <c>seq</c> of the session's last stored message once the command
/// is done (0 for a session with none): a client drops every entry above it.
/// </summary>
public sealed record CommandRan(string Name, string Argument, string Result, int LastSeq) : SessionEvent
{
    public override EventType Type => EventType.Command;
}
