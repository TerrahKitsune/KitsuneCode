namespace KitsuneCode.Core.Events;

public sealed record RunDone(string Finish, int Exit, RunTotals Totals) : SessionEvent
{
    public override EventType Type => EventType.Done;
}
