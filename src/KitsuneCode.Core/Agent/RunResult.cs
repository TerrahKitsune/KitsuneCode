using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;

namespace KitsuneCode.Core.Agent;

/// <summary>How a run ended.</summary>
/// <param name="Finish">The finish: <c>stop</c>, <c>cancelled</c>, <c>limit</c>, <c>context</c>, <c>error</c>, or a verdict for a review.</param>
/// <param name="ExitCode">The exit code for the finish.</param>
/// <param name="Totals">What the run did.</param>
/// <param name="ErrorKind">What failed, for a run that ended <c>error</c> on the provider (or on reaching it); null otherwise.</param>
public sealed record RunResult(string Finish, int ExitCode, RunTotals Totals, ProviderErrorKind? ErrorKind = null);
