using KitsuneCode.Core.Config;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Providers;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Core.Agent;

/// <content>
/// The goal: text the session works towards until a reviewer says it holds (<c>/goal</c>). It is session state, saved on the session's row, and
/// <see cref="GoalRunAsync"/> is the loop that works towards it: a worker turn, a review, and another turn with the reviewer's reason while the review says it does not hold.
/// </content>
public sealed partial class AgentSession
{
    /// <summary>The first wait before a failed turn is continued; each failure in a row doubles it, up to <see cref="MaxRetryWait"/>.</summary>
    public static readonly TimeSpan FirstRetryWait = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(60);

    private static readonly RunTotals NoTotals = new(0, 0, 0, 0, 0, null, 0);

    /// <summary>True while <see cref="GoalRunAsync"/> runs: its turns and reviews then end without a done event and without the session going idle, because the loop ends as one run.</summary>
    private bool _goalLoopActive;

    /// <summary>False for a sub-agent and for a child session (one another session started), which never have a goal.</summary>
    public bool CanHaveGoal => !IsSubAgent && Info.ParentId is null;

    /// <summary>The goal of this session, or null for a regular session.</summary>
    public string? Goal => CanHaveGoal ? Info.Goal : null;

    /// <summary>Sets the goal and saves it on the session's row; null removes it. A session that cannot have a goal refuses one.</summary>
    public void SetGoal(string? goal)
    {
        if (goal is not null && !CanHaveGoal)
        {
            throw new SessionException("A child session has no goal.");
        }

        Info.Goal = goal;
        _services.Store.UpdateSession(Info);
        RaiseChanged();
    }

    /// <summary>Runs a turn on <paramref name="prompt"/> (a plain continue when null), as a goal loop when the session has a goal.</summary>
    public Task<RunResult> RunTurnAsync(string? prompt, IReadOnlyList<ToolImage>? images, CancellationToken cancellationToken, RunLimits? limits = null)
    {
        if (Goal is not null)
        {
            return GoalRunAsync(prompt, images, startedNow: false, cancellationToken, limits);
        }

        return prompt is null ? ContinueAsync(cancellationToken, limits) : RunAsync(prompt, cancellationToken, limits: limits, images: images);
    }

    /// <summary>
    /// Works towards the session's goal as one run: <paramref name="prompt"/> as a turn (a plain continue when null), then a review, and while the review says
    /// <c>incomplete</c> another turn that carries the goal and the reviewer's reason. It ends with one done event: <c>complete</c> or <c>impossible</c> (the goal is removed),
    /// the finish of a turn that cannot go on (<c>limit</c>, <c>context</c>, <c>error</c>, <c>cancelled</c>), <c>no answer</c> from the reviewer, or <c>paused</c> for a first turn
    /// that used no tool, or <c>scheduled</c> for a worker turn that left a wake-up pending (no review: the worker waits for something).
    /// A goal that is not complete or impossible stays on the session. A turn that fails on the connection or the server is
    /// continued after a wait, as many times as it takes.
    /// </summary>
    /// <param name="prompt">The first turn's prompt, or null to continue the history as it is.</param>
    /// <param name="images">Images that go with the prompt.</param>
    /// <param name="startedNow">True when <c>/goal</c> started this: its first turn must use a tool, or something is wrong and the loop stops without a review.</param>
    /// <param name="cancellationToken">Stops the loop (Esc Esc).</param>
    /// <param name="limits">Limits that override the agent's own for each turn, as for <see cref="RunAsync"/>.</param>
    /// <param name="source">The source of a synthetic first prompt (a scheduled turn's); null for one the user sent.</param>
    public async Task<RunResult> GoalRunAsync(string? prompt, IReadOnlyList<ToolImage>? images, bool startedNow, CancellationToken cancellationToken, RunLimits? limits = null, string? source = null)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var total = NoTotals;
        _goalLoopActive = true;
        _queue.Open();
        SetWorking(true);
        try
        {
            if (startedNow)
            {
                Notify($"goal: {Goal}");
            }

            var turn = new GoalTurn(prompt, images, Synthetic: source is not null, source);
            bool mustUseTools = startedNow;
            while (Goal is { } goal)
            {
                var result = await TurnWithRetriesAsync(turn, limits, cancellationToken);
                total = total.Plus(result.Totals);
                if (result.Finish == "cancelled")
                {
                    return Done(result);
                }

                if (result.Finish != "stop")
                {
                    return Pause(result, WhyItEnded(result));
                }

                if (Goal is null)
                {
                    break;
                }

                if (mustUseTools && result.Totals.ToolCalls == 0)
                {
                    return Pause(new RunResult("paused", ExitCode.Failure, NoTotals), "the first turn used no tool, so the work may not have started");
                }

                mustUseTools = false;

                // The worker waits for something (a build, a deploy): it is not finished, so there is nothing to review until the wake-up's turn.
                if (_schedule.WakeUp is { } wakeUp)
                {
                    Notify($"goal waits for the wake-up: {wakeUp.Label}");
                    return Done(new RunResult("scheduled", ExitCode.Scheduled, NoTotals));
                }

                if (await ReviewAndRecordAsync(goal, new Totals(), cancellationToken, waitOutFailures: true) is not { } review)
                {
                    return Done(new RunResult("cancelled", ExitCode.Cancelled, NoTotals));
                }

                if (Goal is null)
                {
                    break;
                }

                switch (review.Verdict)
                {
                    case ReviewVerdict.Complete:
                        SetGoal(null);
                        Notify("goal complete");
                        return Done(new RunResult("complete", ExitCode.Ok, NoTotals));
                    case ReviewVerdict.Impossible:
                        SetGoal(null);
                        Notify("goal ended: the reviewer found it impossible");
                        return Done(new RunResult("impossible", ExitCode.Ok, NoTotals));
                    case ReviewVerdict.NoAnswer:
                        return Pause(new RunResult("no answer", ExitCode.Failure, NoTotals), $"the review gave no answer: {review.Reason}");
                }

                turn = new GoalTurn(GoalMessage.Text(goal, review.Reason), null, Synthetic: true, GoalMessage.Source);
            }

            return Done(new RunResult("stop", ExitCode.Ok, NoTotals));
        }
        finally
        {
            _goalLoopActive = false;
            _queue.Close();
            SetWorking(false);
        }

        RunResult Pause(RunResult result, string why)
        {
            Notify($"goal paused: {why}");
            return Done(result);
        }

        RunResult Done(RunResult result)
        {
            var finished = result with { Totals = total with { Ms = watch.ElapsedMilliseconds } };
            if (finished.Finish == "cancelled")
            {
                _dropQueuedAtNextRun = true;
            }

            _sink.Emit(new RunDone(finished.Finish, finished.ExitCode, finished.Totals));
            return finished;
        }
    }

    /// <summary>The failures that are waited out and tried again rather than paused on: the ones a connection coming back or a server recovering cures.</summary>
    private static bool IsWaitedOut(ProviderErrorKind kind) =>
        kind is ProviderErrorKind.Connection or ProviderErrorKind.Server or ProviderErrorKind.StreamDropped;

    private static string WhyItEnded(RunResult result) => result.Finish switch
    {
        "limit" => "a run limit was reached",
        "context" => "the context is full",
        _ => result.ErrorKind is { } kind ? $"the provider refused ({kind})" : "the turn failed",
    };

    private static string DescribeFailure(ProviderErrorKind kind) => kind switch
    {
        ProviderErrorKind.Connection => "connection lost",
        ProviderErrorKind.Server => "the server failed",
        _ => "the stream was cut off",
    };

    /// <summary>True when nothing is waiting, so the run can end; the queue is closed then, except in a goal loop, which keeps it open between its turns and closes it when it ends.</summary>
    private bool CloseQueueIfEmpty() => _goalLoopActive ? !HasQueued : _queue.CloseIfEmpty();

    /// <summary>Ends a run with its done event, unless the goal loop holds the run: it ends as one.</summary>
    private void EmitDone(RunResult result)
    {
        if (!_goalLoopActive)
        {
            _sink.Emit(new RunDone(result.Finish, result.ExitCode, result.Totals));
        }
    }

    /// <summary>
    /// Runs one turn of the goal. A turn that failed on the connection or the server is continued after a wait that starts at <see cref="FirstRetryWait"/>, doubles
    /// and stops at <see cref="MaxRetryWait"/>, with no limit on the attempts. Any other end, and a cancel of the wait, is the result.
    /// </summary>
    private async Task<RunResult> TurnWithRetriesAsync(GoalTurn turn, RunLimits? limits, CancellationToken cancellationToken)
    {
        var backoff = new Backoff();
        var result = await RunGoalTurnAsync(turn, continueIt: false, limits, cancellationToken);
        while (result is { Finish: "error", ErrorKind: { } kind } && IsWaitedOut(kind))
        {
            if (!await WaitOutAsync(kind, backoff, cancellationToken))
            {
                return new RunResult("cancelled", ExitCode.Cancelled, result.Totals);
            }

            var next = await RunGoalTurnAsync(turn, continueIt: true, limits, cancellationToken);
            result = next with { Totals = result.Totals.Plus(next.Totals) };
        }

        return result;
    }

    /// <summary>Tells the user a failure is being waited out, and waits; false when the wait was cancelled.</summary>
    private async Task<bool> WaitOutAsync(ProviderErrorKind kind, Backoff backoff, CancellationToken cancellationToken)
    {
        var wait = backoff.Next();
        Notify($"{DescribeFailure(kind)}, retrying in {wait.TotalSeconds:0} s");
        try
        {
            await _services.Delay(wait, cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Runs the turn; <paramref name="continueIt"/> carries on a turn that failed, which a failure before the prompt was stored cannot, so that one starts again.</summary>
    private Task<RunResult> RunGoalTurnAsync(GoalTurn turn, bool continueIt, RunLimits? limits, CancellationToken cancellationToken)
    {
        if (turn.Prompt is null || (continueIt && CanContinue))
        {
            return ContinueAsync(cancellationToken, limits);
        }

        return RunAsync(turn.Prompt, cancellationToken, turn.Synthetic, limits, turn.Images, turn.Source);
    }

    /// <summary>The waits between the retries of one failing step: <see cref="FirstRetryWait"/>, doubling up to <see cref="MaxRetryWait"/>.</summary>
    private sealed class Backoff
    {
        private TimeSpan _next = FirstRetryWait;

        public TimeSpan Next()
        {
            var wait = _next;
            _next = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, MaxRetryWait.Ticks));
            return wait;
        }
    }

    /// <summary>One turn of the goal: the message that starts it, or none to continue the history.</summary>
    private sealed record GoalTurn(string? Prompt, IReadOnlyList<ToolImage>? Images, bool Synthetic, string? Source);
}
