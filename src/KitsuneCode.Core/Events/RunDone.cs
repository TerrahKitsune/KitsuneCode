namespace KitsuneCode.Core.Events;

public sealed record RunDone(string Finish, int Exit, RunTotals Totals) : RunEvent;
