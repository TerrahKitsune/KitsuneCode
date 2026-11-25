using System.Text.Json;
using System.Text.Json.Nodes;
using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Mcp;
using KitsuneCode.Core.Tools;
using KitsuneCode.Core.Tools.BuiltIn;
using ModelContextProtocol.Protocol;

namespace KitsuneCode.Core.Control;

/// <summary>One thing a session waits for the user to answer, as <c>kc pending</c> lists it.</summary>
public sealed record PendingInfo(string Id, string Kind, JsonObject Details, DateTimeOffset Since)
{
    public const string Permission = "permission";
    public const string Elicitation = "elicitation";
    public const string Question = "question";

    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["kind"] = Kind, ["since"] = Timestamps.Utc(Since),
        ["details"] = Details.DeepClone(),
    };

    public static PendingInfo FromJson(JsonObject json) => new(
        (string)json["id"]!, (string)json["kind"]!, json["details"]!.AsObject().DeepClone().AsObject(),
        Timestamps.ParseUtc((string)json["since"]!));
}

/// <summary>
/// What a session is waiting for the user to answer: permission requests, MCP elicitations and <c>question</c> calls.
/// Each is listed with an id and can be answered through <see cref="Answer"/> as well as at the window's dialog; the
/// first answer wins, and the dialog closes when the other side answers. A session with no window (a
/// <c>--cli-interactive</c> run) has only <see cref="Answer"/>.
/// </summary>
public sealed class PendingInput
{
    public const string WaitingForPermission = "waiting for permission";
    public const string WaitingForElicitation = "waiting for elicitation";
    public const string WaitingForAnswer = "waiting for an answer";
    const int FinishedKept = 200;

    readonly Lock _gate = new();
    readonly List<Item> _open = [];
    readonly HashSet<string> _finished = [];
    readonly Queue<string> _finishedOrder = new();
    int _next;

    sealed class Item(PendingInfo info, Action<JsonObject> apply)
    {
        public PendingInfo Info { get; } = info;
        public Action<JsonObject> Apply { get; } = apply;
        int _claimed;
        public bool Claim() => Interlocked.Exchange(ref _claimed, 1) == 0;
    }

    /// <summary>What the oldest open request makes the session wait for, or null when nothing waits.</summary>
    public string? Waiting
    {
        get
        {
            lock (_gate)
            {
                return _open.Count == 0 ? null : _open[0].Info.Kind switch
                {
                    PendingInfo.Permission => WaitingForPermission,
                    PendingInfo.Elicitation => WaitingForElicitation,
                    _ => WaitingForAnswer,
                };
            }
        }
    }

    public IReadOnlyList<PendingInfo> List()
    {
        lock (_gate) return [.. _open.Select(i => i.Info)];
    }

    /// <summary>Answers an open request. Throws <see cref="SessionException"/> for an unknown id, an id already answered, or an answer that doesn't fit.</summary>
    public void Answer(string id, JsonObject answer)
    {
        Item? item;
        lock (_gate)
        {
            item = _open.FirstOrDefault(i => i.Info.Id == id);
            if (item is null)
                throw new SessionException(_finished.Contains(id) ? $"{id} was already answered." : $"No pending input {id}.");
        }
        item.Apply(answer);
    }

    Item Open(string kind, JsonObject details, Action<JsonObject> apply)
    {
        lock (_gate)
        {
            var item = new Item(new PendingInfo($"p{++_next}", kind, details, DateTimeOffset.UtcNow), apply);
            _open.Add(item);
            return item;
        }
    }

    void Close(Item item)
    {
        lock (_gate)
        {
            if (!_open.Remove(item)) return;
            _finished.Add(item.Info.Id);
            _finishedOrder.Enqueue(item.Info.Id);
            if (_finishedOrder.Count > FinishedKept) _finished.Remove(_finishedOrder.Dequeue());
        }
    }

    /// <summary>
    /// Registers a request and waits for its answer from <paramref name="window"/> (the dialog; null when nobody is at a
    /// window) or from <see cref="Answer"/>, whichever comes first. When the answer comes from outside, the window's
    /// ask is cancelled so its dialog closes. A cancelled run ends the request with <paramref name="onCancel"/>.
    /// </summary>
    async Task<T> AskAsync<T>(string kind, JsonObject details, Func<CancellationToken, Task<T>>? window, Func<JsonObject, T> parse, T onCancel, CancellationToken cancellationToken)
    {
        var remote = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Item? item = null;
        item = Open(kind, details, answer =>
        {
            var value = parse(answer);
            if (!item!.Claim()) throw new SessionException($"{item.Info.Id} was already answered.");
            Close(item);
            remote.TrySetResult(value);
        });
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
        using var windowCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<T>? asked = window?.Invoke(windowCancel.Token);
        try
        {
            var first = await Task.WhenAny(remote.Task, asked ?? new TaskCompletionSource<T>().Task, cancelled.Task);
            if (first == remote.Task)
            {
                windowCancel.Cancel();
                return await remote.Task;
            }
            if (first == asked)
                return item.Claim() ? await asked : await remote.Task;
            item.Claim();
            return onCancel;
        }
        finally
        {
            Close(item);
            if (asked is not null) _ = asked.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        }
    }

    // ---- wrapping the ways of asking

    public IPermissionPrompt WrapPermission(IPermissionPrompt? window) => new PermissionAsk(this, window);
    public IElicitationHandler WrapElicitation(IElicitationHandler? window) => new ElicitationAsk(this, window);
    public IQuestionAsker WrapQuestions(IQuestionAsker? window) => new QuestionAsk(this, window);

    sealed class PermissionAsk(PendingInput owner, IPermissionPrompt? window) : IPermissionPrompt
    {
        public Task<PermissionAnswer> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            var details = new JsonObject
            {
                ["tool"] = request.Tool, ["reason"] = request.Reason, ["remembers"] = request.Remembers,
                ["places"] = new JsonArray([.. (request.Places ?? []).Select(p => (JsonNode?)p)]), ["inGit"] = request.InGit,
                ["text"] = PermissionText.Describe(request.Tool, request.Input, request.WorkingFolder ?? Directory.GetCurrentDirectory()),
                ["input"] = request.Input.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(request.Input.GetRawText()),
                ["repeatedCalls"] = request.RepeatedCalls,
            };
            // Nothing to remember (a repeated call, a write in .git): there is no such thing as always.
            bool nothingToRemember = request.RepeatedCalls is not null || request.Remembers is null;
            return owner.AskAsync(PendingInfo.Permission, details, window is null ? null : ct => window.AskAsync(request, ct),
                answer => PendingAnswers.ParsePermission(answer, nothingToRemember), PermissionAnswer.Deny, cancellationToken);
        }
    }

    sealed class ElicitationAsk(PendingInput owner, IElicitationHandler? window) : IElicitationHandler
    {
        public async ValueTask<ElicitResult> ElicitAsync(string server, ElicitRequestParams request, CancellationToken cancellationToken)
        {
            var details = new JsonObject
            {
                ["server"] = server, ["message"] = request.Message,
                ["schema"] = JsonSerializer.SerializeToNode(request.RequestedSchema),
            };
            return await owner.AskAsync(PendingInfo.Elicitation, details,
                window is null ? null : async ct => await window.ElicitAsync(server, request, ct),
                PendingAnswers.ParseElicitation, new ElicitResult { Action = "cancel" }, cancellationToken);
        }
    }

    sealed class QuestionAsk(PendingInput owner, IQuestionAsker? window) : IQuestionAsker
    {
        public Task<IReadOnlyList<QuestionAnswer>?> AskAsync(IReadOnlyList<Question> questions, CancellationToken cancellationToken)
        {
            var details = new JsonObject
            {
                ["questions"] = new JsonArray([.. questions.Select(q => (JsonNode)new JsonObject
                {
                    ["question"] = q.Text, ["header"] = q.Header, ["multiSelect"] = q.MultiSelect,
                    ["options"] = new JsonArray([.. q.Options.Select(o => (JsonNode)new JsonObject { ["label"] = o.Label, ["description"] = o.Description })]),
                })]),
            };
            return owner.AskAsync<IReadOnlyList<QuestionAnswer>?>(PendingInfo.Question, details,
                window is null ? null : ct => window.AskAsync(questions, ct),
                answer => PendingAnswers.ParseQuestion(questions, answer), null, cancellationToken);
        }
    }
}
