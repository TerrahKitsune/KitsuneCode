using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Processes;
using KitsuneCode.Core.Tools;

namespace KitsuneCode.Cli.Headless;

/// <summary>
/// <c>kc run --cli-interactive</c>: headless, but alive between turns and controlled through the CLI. A turn starts with
/// the first prompt on stdin, if any, or <c>kc send</c>; <c>kc cancel</c> stops only the turn; asks wait for
/// <c>kc answer</c> (they are pending input, not denied); scheduled turns fire when due; <c>kc end</c>, Ctrl+C, SIGTERM or
/// the idle timeout (which counts only while nothing is scheduled) end it with exit 0, and the session and its lock are released as for any run.
/// </summary>
internal sealed class InteractiveRun : IDisposable
{
    public static readonly TimeSpan ParentCheckEvery = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(5);

    private readonly AgentSession _session;
    private readonly EventBroadcaster _events;
    private readonly PendingInput _pending;
    private readonly RunLimits _limits;
    private readonly TimeSpan? _idleTimeout;
    private readonly Func<bool>? _parentAlive;
    private readonly CancellationTokenSource _end = new();

    private readonly Lock _gate = new();

    private DateTime _parentCheckedAt = DateTime.UtcNow;

    private CancellationTokenSource? _turnCancel;
    private Task? _turn;
    private DateTime _idleSince = DateTime.UtcNow;
    private bool _wasScheduled;

    /// <summary>Set once the run is shutting down, under the gate: no turn may start after the last one has been collected.</summary>
    private bool _closing;

    /// <param name="parentAlive">For a child of another session: says whether the parent is still there; the run ends, as <c>kc end</c> does, when it isn't.</param>
    public InteractiveRun(AgentSession session, EventBroadcaster events, PendingInput pending, RunLimits limits, TimeSpan? idleTimeout, Func<bool>? parentAlive = null)
    {
        _parentAlive = parentAlive;
        _session = session;
        _events = events;
        _pending = pending;
        _limits = limits;
        _idleTimeout = idleTimeout;

        // Installed here, before the session event announces the run: a SIGTERM that follows it ends the run cleanly.
        JobObject.GracefulStop = () =>
        {
            End();
            return true;
        };
    }

    private bool Running
    {
        get
        {
            lock (_gate)
            {
                return _turn is { IsCompleted: false };
            }
        }
    }

    public Task<int> RunAsync(string firstPrompt, string startSource) => RunAsync(Task.FromResult(firstPrompt), startSource);

    /// <param name="firstPrompt">The first prompt, once it has been read: the run is up and takes messages before that.</param>
    public async Task<int> RunAsync(Task<string> firstPrompt, string startSource)
    {
        var target = new ControlTarget(
            _session,
            () => Running,
            _pending,
            (text, _) => Task.FromResult(Send(text)),
            _ => Task.FromResult(Cancel()),
            end: End,
            startRun: StartRun,
            sendWithImages: (text, images, _) => Task.FromResult(Send(text, images)));
        ConsoleCancelEventHandler onCtrlC = (_, e) =>
        {
            e.Cancel = true;
            End();
        };
        Console.CancelKeyPress += onCtrlC;
        ControlServer? server = null;
        try
        {
            try
            {
                server = new ControlServer(_session.Id, target, _events);
            }
            catch (IOException e)
            {
                _session.Notify($"The control pipe could not be opened: {e.Message}");
            }
            _ = _session.StartAsync(startSource, _end.Token).ContinueWith(
                hooks => _session.Notify($"SessionStart hooks failed: {hooks.Exception!.GetBaseException().Message}"),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            _ = SendFirstPromptAsync(firstPrompt);
            await WaitForEndAsync();
            return ExitCode.Ok;
        }
        finally
        {
            Console.CancelKeyPress -= onCtrlC;
            JobObject.GracefulStop = null;
            Task? turn;
            lock (_gate)
            {
                _closing = true;
                _turnCancel?.Cancel();
                turn = _turn;
            }
            if (turn is not null)
            {
                try
                {
                    await turn.WaitAsync(CancelGrace);
                }
                catch (Exception e) when (e is TimeoutException or OperationCanceledException)
                {
                    _session.Log.Write($"the turn did not end within {CancelGrace.TotalSeconds:0} s of the end request");
                }
            }
            server?.Dispose();
        }
    }

    public void Dispose()
    {
        JobObject.GracefulStop = null;
        _end.Dispose();
        lock (_gate)
        {
            // A turn that outlived the end request still holds its token, so its source is left to the collector.
            if (_turn is not { IsCompleted: false })
            {
                _turnCancel?.Dispose();
            }
        }
    }

    /// <summary>Sends the first prompt once it has been read; a run whose stdin never ends goes on without one.</summary>
    private async Task SendFirstPromptAsync(Task<string> reading)
    {
        string prompt;
        try
        {
            prompt = await reading;
        }
        catch (IOException e)
        {
            _session.Notify($"The first prompt could not be read from stdin: {e.Message}");
            return;
        }

        if (string.IsNullOrWhiteSpace(prompt))
        {
            return;
        }

        try
        {
            Send(prompt);
        }
        catch (SessionException)
        {
            // The run ended before stdin did: there is no turn left to start.
        }
    }

    /// <summary>A message: steering while a turn runs, else a new turn.</summary>
    private string Send(string text, IReadOnlyList<ToolImage>? images = null)
    {
        lock (_gate)
        {
            if (_closing)
            {
                throw new SessionException("The session is ending.");
            }

            if (_turn is { IsCompleted: false })
            {
                _session.QueueMessage(text, images);
                return ControlTarget.Queued;
            }
            StartTurn(text, images);
            return ControlTarget.Started;
        }
    }

    /// <summary>Starts the run of <c>compact</c>, <c>continue</c>, <c>review</c> or <c>goal</c> as a turn of this run, under its lock.</summary>
    private void StartRun(SessionCommand command)
    {
        lock (_gate)
        {
            if (_closing)
            {
                throw new SessionException("The session is ending.");
            }

            if (_turn is { IsCompleted: false })
            {
                throw new SessionException(ConsoleCommands.RunInProgress);
            }

            switch (command)
            {
                case CompactNow:
                    StartTurn(_session.CompactRunAsync);
                    break;
                case ContinueRun:
                    StartTurn(token => _session.RunTurnAsync(prompt: null, images: null, token, _limits));
                    break;
                case GoalNow goal:
                    _session.SetGoal(goal.Text);
                    StartTurn(token => _session.GoalRunAsync(goal.Text, images: null, startedNow: true, token, _limits));
                    break;
                case ReviewNow review:
                    StartTurn(token => _session.ReviewRunAsync(review.Text, token));
                    break;
                default:
                    throw new SessionException($"This session does not start {command.GetType().Name} from a command.");
            }
        }
    }

    private void StartTurn(string text, IReadOnlyList<ToolImage>? images = null) => StartTurn(token => _session.RunTurnAsync(text, images, token, _limits));

    private void StartTurn(Func<CancellationToken, Task<RunResult>> work)
    {
        _turnCancel?.Dispose();
        _turnCancel = new CancellationTokenSource();
        var token = _turnCancel.Token;
        _idleSince = DateTime.UtcNow;
        _turn = Task.Run(async () =>
        {
            var result = await EndingAsync(work, token);
            Finished(result);
        });
    }

    /// <summary>A turn that throws ends as a failed one, with its error and done events, so whoever waits for it hears it end and the next turn can start.</summary>
    private async Task<RunResult> EndingAsync(Func<CancellationToken, Task<RunResult>> work, CancellationToken token)
    {
        try
        {
            return await work(token);
        }
        catch (Exception e)
        {
            _session.Log.Write("turn failed", e);
            var result = new RunResult("error", ExitCode.Failure, new RunTotals(0, 0, 0, 0, 0, null, 0));
            _events.Emit(new RunError($"The run failed: {e.Message}", false));
            _events.Emit(new RunDone(result.Finish, result.ExitCode, result.Totals));
            return result;
        }
    }

    /// <summary>A message that arrived just after the turn's last step starts the next turn; the rest of what was queued follows as steering.</summary>
    private void Finished(RunResult result)
    {
        lock (_gate)
        {
            _idleSince = DateTime.UtcNow;
            if (_end.IsCancellationRequested || _closing)
            {
                return;
            }

            if (result.ExitCode == ExitCode.Cancelled)
            {
                // There is no input box to hand them back to, and a sender may be waiting on one: they are the next turn's prompt.
                var stopped = _session.UnqueueAll();
                if (stopped.Count > 0)
                {
                    StartTurn(string.Join("\n\n", stopped.Select(m => m.Text)), [.. stopped.SelectMany(m => m.Images ?? [])]);
                }

                return;
            }
            if (_session.UnqueueOldest() is { } next)
            {
                StartTurn(next.Text, next.Images);
            }
        }
    }

    /// <summary>Starts the turn of a schedule entry that has come due, while no turn runs and no message waits to start one.</summary>
    private void FireDue()
    {
        lock (_gate)
        {
            if (_closing || _turn is { IsCompleted: false } || _session.HasQueued)
            {
                return;
            }

            if (_session.TakeDue() is { } entry)
            {
                StartTurn(token => _session.RunScheduledAsync(entry, token, _limits));
            }
        }
    }

    private string Cancel()
    {
        lock (_gate)
        {
            if (_turn is not { IsCompleted: false })
            {
                return ControlTarget.NothingRunning;
            }

            _turnCancel!.Cancel();
            return ControlTarget.Cancelled;
        }
    }

    private void End()
    {
        _end.Cancel();
    }

    private async Task WaitForEndAsync()
    {
        while (!_end.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(200, _end.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (_parentAlive is not null && DateTime.UtcNow - _parentCheckedAt >= ParentCheckEvery)
            {
                _parentCheckedAt = DateTime.UtcNow;
                if (!_parentAlive())
                {
                    _session.Notify("The session that started this one has ended: ending.");
                    break;
                }
            }
            if (Running || _pending.List().Count > 0)
            {
                continue;
            }

            FireDue();
            DateTime since;
            lock (_gate)
            {
                // A pending schedule keeps the run alive: the idle time counts from the first tick that finds it empty, or from the last turn's end if that is later.
                var scheduled = _session.Schedule.Count > 0;
                if (scheduled || _wasScheduled)
                {
                    _idleSince = DateTime.UtcNow;
                }

                _wasScheduled = scheduled;

                since = _idleSince;
            }

            if (_idleTimeout is not { } limit)
            {
                continue;
            }

            if (DateTime.UtcNow - since >= limit)
            {
                _session.Notify($"Idle for {limit}: ending.");
                break;
            }
        }
    }
}
