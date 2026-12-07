using KitsuneCode.Core.Conversation;
using KitsuneCode.Core.Events;
using KitsuneCode.Core.Tools.BuiltIn;

namespace KitsuneCode.Core.Agent;

/// <content>
/// Reviews: a sub-agent run that judges whether the work in this session meets a text, and answers through <c>review_answer</c>. It has the
/// session's agent, tools (without <c>write</c> and <c>edit</c>) and model, its own empty context and a system prompt of its own, and changes
/// nothing of the session's conversation.
/// </content>
public sealed partial class AgentSession
{
    /// <summary>What the run id of a review (the <see cref="AgentSession.SubagentId"/> of its messages) starts with.</summary>
    public const string ReviewIdPrefix = "review_";

    /// <summary>The system prompt of a reviewer, in place of its agent's.</summary>
    public const string ReviewSystemPrompt = $"""
        You are a reviewer. Another agent did work in a session. You are given a text, and you judge whether it holds for that work. You answer by calling {ReviewAnswerTool.ToolName}.

        - You judge; you change nothing. Do not create, edit, delete or move anything, or take any other action that changes the project or anything outside it, by any route and whatever the tool is: a shell command or a call to an MCP server can change things as much as an editor can. Use them to look and to check (read files, run the tests, open the page), not to fix.
        - Look at the real state of the work first (the files, the build, the tests, the running program, whatever the text is about). Do not take the agent's word that something is done.
        - {ReviewReadTool.ToolName} shows what the agent was asked and what it did, to help you find where to look. Use its search and last parameters rather than reading a long conversation whole.
        - Finish by calling {ReviewAnswerTool.ToolName} once, with the verdict and a reason that says what you checked and what you found. Verdicts: complete, when the text holds in full; incomplete, when it does not or you could not show that it does; impossible, when the agent and tools at hand have no way to do or to check what the text asks for.
        - Nobody can answer a question from you. A permission your rules ask about is declined.
        """;

    /// <summary>What a reviewer that stopped without answering is told, once.</summary>
    public const string ReviewNudge = $"You stopped without answering the review. Call {ReviewAnswerTool.ToolName} now with your verdict and your reason; if you cannot judge, answer incomplete or impossible and say why.";

    /// <summary>The answer a reviewer gave; null until it does. Set on a reviewer only.</summary>
    private ReviewResult? _reviewAnswer;

    /// <summary>True on a reviewer: the sub-agent run that <see cref="RunReviewAsync"/> starts.</summary>
    public bool IsReview { get; private set; }

    /// <summary>Whether this reviewer has answered; its loop ends after the tools of that step.</summary>
    private bool ReviewAnswered => _reviewAnswer is not null;

    /// <summary>
    /// Reviews now as a run of its own (<c>/review</c>): it adds the answer to the session as a user message (<see cref="ReviewMessage"/>), then ends with a done event, as a turn does, so
    /// whoever waits for the session sees it end. It finishes as the verdict (<c>complete</c>, <c>incomplete</c>, <c>impossible</c> or
    /// <c>no answer</c>), or as <c>cancelled</c>, which adds nothing to the conversation.
    /// </summary>
    public async Task<RunResult> ReviewRunAsync(string text, CancellationToken cancellationToken)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var totals = new Totals();
        SetWorking(true);
        try
        {
            if (await ReviewAndRecordAsync(text, totals, cancellationToken) is not { } review)
            {
                return Done("cancelled", ExitCode.Cancelled);
            }

            return Done(review.VerdictName, review.Verdict == ReviewVerdict.NoAnswer ? ExitCode.Failure : ExitCode.Ok);
        }
        finally
        {
            SetWorking(false);
        }

        RunResult Done(string finish, int exit)
        {
            var result = new RunResult(finish, exit, totals.ToEvent(watch.ElapsedMilliseconds));
            EmitDone(result);
            return result;
        }
    }

    /// <summary>
    /// Reviews the session's work against <paramref name="text"/> with a reviewer on the session's current model and effort, and returns
    /// its answer. <paramref name="id"/> is the review's run id: the <c>review</c> tool passes its call's, so the progress events update that call's block.
    /// A review that is cancelled, hits a limit or fails is a <see cref="ReviewVerdict.NoAnswer"/> that says so, not an exception.
    /// The reviewer's messages are stored on the session's row tagged with the review's id.
    /// </summary>
    internal async Task<ReviewResult> RunReviewAsync(string id, string text, CancellationToken cancellationToken)
    {
        var totals = _runTotals ?? new Totals();
        var limits = _runLimits ?? EffectiveLimits(null);
        var observer = new SubAgentObserver(this, id);
        AgentSession? reviewer = null;
        Interlocked.Increment(ref _subAgentsRunning);
        try
        {
            reviewer = new AgentSession(this, id, observer);
            reviewer.InitReview(this);
            var result = await reviewer.RunSubAsync(ReviewTask(text), cancellationToken, limits, totals);
            if (result.Finish == "stop" && !reviewer.ReviewAnswered)
            {
                Log.Write($"review {id} stopped without an answer; asking once more");
                result = await reviewer.RunSubAsync(ReviewNudge, cancellationToken, limits, totals, synthetic: true);
            }

            if (reviewer._reviewAnswer is { } answer)
            {
                return answer;
            }

            string why = result.Finish switch
            {
                "stop" => $"the reviewer stopped without calling {ReviewAnswerTool.ToolName}, even when asked again",
                "limit" => $"the review stopped at the run limit {observer.Limit}",
                "context" => "the reviewer's context filled up and compaction could not make room",
                "cancelled" => "the review was cancelled",
                _ => observer.Error ?? "the review failed",
            };
            return new ReviewResult(ReviewVerdict.NoAnswer, why, reviewer.LastAnswer(), result.ErrorKind);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Write($"review {id} failed", e);
            return new ReviewResult(ReviewVerdict.NoAnswer, $"the review failed: {e.Message}", reviewer?.LastAnswer());
        }
        catch (OperationCanceledException)
        {
            return new ReviewResult(ReviewVerdict.NoAnswer, "the review was cancelled", reviewer?.LastAnswer());
        }
        finally
        {
            Interlocked.Decrement(ref _subAgentsRunning);
        }
    }

    /// <summary>The messages of the session under review, as of now; on a reviewer, the session that started it.</summary>
    internal IReadOnlyList<Message> ReviewedMessages()
    {
        var reviewed = _parent ?? this;
        lock (reviewed._messagesLock)
        {
            return [.. reviewed._messages];
        }
    }

    /// <summary>Records the reviewer's answer; false when it already answered.</summary>
    internal bool RecordReviewAnswer(ReviewVerdict verdict, string reason)
    {
        if (_reviewAnswer is not null)
        {
            return false;
        }

        _reviewAnswer = new ReviewResult(verdict, reason);
        return true;
    }

    private static string ReviewTask(string text) =>
        $"Review whether this holds for the work in the session under review:\n\n{text}";

    /// <summary>
    /// Reviews the session's work against <paramref name="text"/> and adds the answer to the session as a user message (<see cref="ReviewMessage"/>). Null when the review was cancelled,
    /// which adds nothing to the conversation. With <paramref name="waitOutFailures"/> (the goal loop) a review that failed on the connection or the server is waited out and run again, as a turn is, and nothing is added for the failed ones.
    /// </summary>
    private async Task<ReviewResult?> ReviewAndRecordAsync(string text, Totals totals, CancellationToken cancellationToken, bool waitOutFailures = false)
    {
        _runTotals = totals;
        _runLimits = EffectiveLimits(null);
        try
        {
            string id = ReviewIdPrefix + Ids.New();
            _sink.Emit(new ReviewStarted(id, text));
            var backoff = new Backoff();
            while (true)
            {
                var review = await RunReviewAsync(id, text, cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                if (waitOutFailures && review.ErrorKind is { } kind && IsWaitedOut(kind))
                {
                    if (!await WaitOutAsync(kind, backoff, cancellationToken))
                    {
                        return null;
                    }

                    continue;
                }

                AddUserMessage(ReviewMessage.Text(text, review), synthetic: true, source: ReviewMessage.Source);
                return review;
            }
        }
        finally
        {
            _runTotals = null;
            _runLimits = null;
        }
    }

    /// <summary>Sets a reviewer up: a sub-agent on the session's own model and effort, with the reviewer's tools and prompt.</summary>
    private void InitReview(AgentSession reviewed)
    {
        IsReview = true;
        InitSubAgent(reviewed, reviewed.Model.Name, reviewed.ReasoningEffort);
    }
}
