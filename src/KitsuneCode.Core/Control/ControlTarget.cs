using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Control;

/// <summary>
/// What the control pipe of one live session acts on. The front end supplies how a message is delivered, how a
/// run is cancelled and how a console command is carried out, so the pipe takes the same paths as the keyboard (the
/// full-screen view's run on its UI thread, headless mode's cancellation token).
/// </summary>
/// <param name="session">The session.</param>
/// <param name="running">Whether a turn is running.</param>
/// <param name="pending">The input the session waits for, or null for a front end that has none.</param>
/// <param name="send">Delivers a user message.</param>
/// <param name="cancel">Cancels the running turn.</param>
/// <param name="command">Carries a console command out on the front end (name, argument); null calls <see cref="ConsoleCommands"/> directly, which a front end with nothing to redraw does.</param>
/// <param name="end">What ends the session, for a front end that stays alive between turns.</param>
/// <param name="exitsOnCancel">True when cancelling the run ends the process.</param>
/// <param name="startRun">Starts the run of <see cref="CompactNow"/>, <see cref="ContinueRun"/> or <see cref="ReviewNow"/> on the front end's own turn owner; used by the direct call of <paramref name="command"/>.</param>
/// <param name="sendWithImages">Delivers a user message with images attached, as <paramref name="send"/> delivers one without; null for a front end that can't.</param>
public sealed class ControlTarget(
    AgentSession session,
    Func<bool> running,
    PendingInput? pending,
    Func<string, CancellationToken, Task<string>> send,
    Func<CancellationToken, Task<string>> cancel,
    Func<string, string, CancellationToken, Task<CommandResult>>? command = null,
    Action? end = null,
    bool exitsOnCancel = false,
    Action<SessionCommand>? startRun = null,
    Func<string, IReadOnlyList<ToolImage>, CancellationToken, Task<string>>? sendWithImages = null)
{
    public const string Queued = "queued";
    public const string Started = "started";
    public const string Cancelled = "cancelled";
    public const string Answered = "answered";
    public const string NothingRunning = "idle";

    public const string SwitchAgent = "agent";
    public const string SwitchModel = "model";
    public const string SwitchEffort = "effort";

    /// <summary>True when cancelling the run ends the process (plain <c>kc run</c>), so a caller can wait for it to be gone.</summary>
    public bool ExitsOnCancel => exitsOnCancel;

    /// <summary>The ordinary path: steering while the controller runs, else a new turn.</summary>
    public static ControlTarget ForController(SessionController controller, PendingInput? pending = null) => new(
        controller.Session,
        () => controller.Running,
        pending,
        (text, _) =>
        {
            if (controller.Running)
            {
                if (!controller.Session.TryQueueMessage(text))
                {
                    throw new SessionException("The run is past its last step and can't take the message.");
                }

                return Task.FromResult(Queued);
            }
            controller.Execute(new SendMessage(text));
            return Task.FromResult(Started);
        },
        _ =>
        {
            if (!controller.Running)
            {
                return Task.FromResult(NothingRunning);
            }

            controller.Execute(new CancelRun());
            return Task.FromResult(Cancelled);
        },
        startRun: controller.Execute,
        sendWithImages: (text, images, _) =>
        {
            if (controller.Running)
            {
                if (!controller.Session.TryQueueMessage(text, images))
                {
                    throw new SessionException("The run is past its last step and can't take the message.");
                }

                return Task.FromResult(Queued);
            }

            controller.Execute(new SendMessage(text, images));
            return Task.FromResult(Started);
        });

    public SessionStatus Status() => SessionStatus.Of(session, running(), pending?.Waiting, Environment.ProcessId);

    public IReadOnlyList<PendingInfo> Pending() => pending?.List() ?? [];

    /// <summary>
    /// Follows what a stream reports: <paramref name="stateChanged"/> gets the status as it now stands whenever something it shows changes (the
    /// session's settings, a turn starting or ending, input becoming pending or answered), <paramref name="opened"/> each request for input and
    /// <paramref name="answered"/> the id of each that is over. <paramref name="queuedReturned"/> is called when queued messages were given back
    /// instead of being taken into a turn. The callbacks may run on any thread.
    /// </summary>
    public IDisposable Watch(Action<SessionStatus> stateChanged, Action<PendingInfo> opened, Action<string> answered, Action queuedReturned)
    {
        void SessionChanged() => stateChanged(StateStatus());

        void Opened(PendingInfo info)
        {
            opened(info);
            stateChanged(StateStatus());
        }

        void Closed(string id)
        {
            answered(id);
            stateChanged(StateStatus());
        }

        session.Changed += SessionChanged;
        session.QueuedReturned += queuedReturned;
        if (pending is not null)
        {
            pending.Opened += Opened;
            pending.Closed += Closed;
        }

        return new Watching(() =>
        {
            session.Changed -= SessionChanged;
            session.QueuedReturned -= queuedReturned;
            if (pending is not null)
            {
                pending.Opened -= Opened;
                pending.Closed -= Closed;
            }
        });
    }

    /// <summary>Answers pending input, as the dialog would.</summary>
    public void Answer(string pendingId, System.Text.Json.Nodes.JsonObject answer)
    {
        if (pending is null)
        {
            throw new SessionException($"No pending input {pendingId}.");
        }

        pending.Answer(pendingId, answer);
    }

    /// <summary>Delivers a user message: <see cref="Queued"/> when a run takes it as steering, <see cref="Started"/> when it began a turn.</summary>
    public Task<string> SendAsync(string text, CancellationToken cancellationToken) => send(text, cancellationToken);

    /// <summary>
    /// <see cref="SendAsync(string, CancellationToken)"/> with the image files <paramref name="imageFiles"/> (full paths) attached, saved in the session's log folder as an
    /// attached image is. A model that can't see images, a file that is not an image or can't be read, and a front end that can't take images refuse the message.
    /// </summary>
    public async Task<string> SendAsync(string text, IReadOnlyList<string> imageFiles, CancellationToken cancellationToken)
    {
        if (imageFiles.Count == 0)
        {
            return await send(text, cancellationToken);
        }

        var deliver = sendWithImages ?? throw new SessionException("This session can't take images with a message.");
        await session.LoadedModelLookup;
        if (!session.Vision)
        {
            throw new SessionException("This model can't see images, so none can be attached. kc model switches model.");
        }

        var images = new List<ToolImage>();
        foreach (string file in imageFiles)
        {
            if (!Path.IsPathFullyQualified(file) || ReadTool.ImageMimeType(file) is not { } mime)
            {
                throw new SessionException($"{file} is not an image file (png, jpg, gif or webp) given by its full path.");
            }

            try
            {
                images.Add(ToolImage.Save(await File.ReadAllBytesAsync(file, cancellationToken), mime, session.LogDir, "file-" + Conversation.Ids.New(), images.Count + 1));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new SessionException($"Can't read {file}: {e.Message}");
            }
        }

        return await deliver(text, images, cancellationToken);
    }

    /// <summary>The session's MCP servers and how each is doing.</summary>
    public IReadOnlyList<McpServerStatus> McpServers() => session.Mcp.Status();

    /// <summary>The messages waiting for the running turn, oldest first.</summary>
    public IReadOnlyList<QueuedInfo> QueuedMessages() => [.. session.Queued().Select(QueuedInfo.Of)];

    /// <summary>Takes back the queued message <paramref name="id"/>; a <see cref="SessionException"/> when it is not waiting.</summary>
    public QueuedInfo Unqueue(string id) => session.Unqueue(id) is { } removed
        ? QueuedInfo.Of(removed)
        : throw new SessionException($"No queued message {id}: it may have been taken into the turn already.");

    /// <summary>Cancels the running turn like Esc-Esc: <see cref="Cancelled"/>, or <see cref="NothingRunning"/>.</summary>
    public Task<string> CancelAsync(CancellationToken cancellationToken) => cancel(cancellationToken);

    /// <summary>Carries out a console command (see <see cref="ConsoleCommands"/>) and returns the status after it with what it did. A refusal is a <see cref="SessionException"/>.</summary>
    public async Task<(SessionStatus Status, CommandResult Result)> CommandAsync(string name, string argument, CancellationToken cancellationToken)
    {
        var result = command is null
            ? await new ConsoleCommands(session, running, send, startRun).RunAsync(name, argument, cancellationToken)
            : await command(name, argument, cancellationToken);
        return (Status(), result);
    }

    /// <summary>Whether the command <paramref name="name"/> starts a run or joins the running turn: a built-in one that does, or one of the agent's skills.</summary>
    public bool StartsRun(string name) => ConsoleCommands.StartsRun(name) || (!ConsoleCommands.IsBuiltIn(name) && session.Agent.Skills.Find(name.Trim().TrimStart('/')) is not null);

    /// <summary>Hands <paramref name="deliver"/> the events after message <paramref name="from"/>, then calls <paramref name="subscribe"/>, with no event between them lost or heard twice; see <see cref="AgentSession.CatchUp"/>.</summary>
    public void CatchUp(string from, int? last, Action<IReadOnlyList<Events.SessionEvent>> deliver, Action subscribe) => session.CatchUp(from, last, deliver, subscribe);

    /// <summary>Checks that this session stays alive between turns (<c>kc run --cli-interactive</c>; others refuse) and returns what ends it, to be run once the reply has gone out.</summary>
    public Action PrepareEnd() => end ?? throw new SessionException($"Session {session.Id} was not started with kc run --cli-interactive, so there is nothing to end; it closes when its run or window does.");

    /// <summary>The text of the last answer the model gave, or null before there is one.</summary>
    public string? LastAnswer() => session.LastAnswer();

    /// <summary>The status as a state event reports it: running is what the session itself is doing, which changes the moment a turn starts or ends.</summary>
    private SessionStatus StateStatus() => SessionStatus.Of(session, session.Working, pending?.Waiting, Environment.ProcessId);

    private sealed class Watching(Action stop) : IDisposable
    {
        public void Dispose() => stop();
    }
}
