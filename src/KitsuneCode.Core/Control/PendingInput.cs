using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Core.Control;

/// <summary>What a session is waiting for the user to answer, so a status can say so.</summary>
public sealed class PendingInput
{
    public const string WaitingForPermission = "waiting for permission";
    public const string WaitingForElicitation = "waiting for elicitation";
    public const string WaitingForAnswer = "waiting for an answer";

    readonly List<string> _open = [];

    /// <summary>The oldest open request, or null when nothing waits.</summary>
    public string? Waiting { get { lock (_open) return _open.Count > 0 ? _open[0] : null; } }

    public IDisposable Begin(string kind)
    {
        lock (_open) _open.Add(kind);
        return new Open(this, kind);
    }

    sealed class Open(PendingInput owner, string kind) : IDisposable
    {
        int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) lock (owner._open) owner._open.Remove(kind);
        }
    }

    public IPermissionPrompt Wrap(IPermissionPrompt prompt) => new PermissionAsk(this, prompt);
    public IElicitationHandler Wrap(IElicitationHandler handler) => new ElicitationPrompt(this, handler);
    public IQuestionAsker? Wrap(IQuestionAsker? asker) => asker is null ? null : new QuestionPrompt(this, asker);

    sealed class PermissionAsk(PendingInput owner, IPermissionPrompt inner) : IPermissionPrompt
    {
        public async Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            using var _ = owner.Begin(WaitingForPermission);
            return await inner.AskAsync(request, cancellationToken);
        }
    }

    sealed class ElicitationPrompt(PendingInput owner, IElicitationHandler inner) : IElicitationHandler
    {
        public async ValueTask<ElicitResult> ElicitAsync(string server, ElicitRequestParams request, CancellationToken cancellationToken)
        {
            using var _ = owner.Begin(WaitingForElicitation);
            return await inner.ElicitAsync(server, request, cancellationToken);
        }
    }

    sealed class QuestionPrompt(PendingInput owner, IQuestionAsker inner) : IQuestionAsker
    {
        public async Task<IReadOnlyList<QuestionAnswer>?> AskAsync(IReadOnlyList<Question> questions, CancellationToken cancellationToken)
        {
            using var _ = owner.Begin(WaitingForAnswer);
            return await inner.AskAsync(questions, cancellationToken);
        }
    }
}
