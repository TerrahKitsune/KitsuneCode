using KitsuneCode.Core.Events;

namespace KitsuneCode.Core.Agent;

/// <summary>How a run ended.</summary>
public sealed record RunResult(string Finish, int ExitCode, RunTotals Totals);
