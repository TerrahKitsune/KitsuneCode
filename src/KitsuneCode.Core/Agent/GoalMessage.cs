namespace KitsuneCode.Core.Agent;

/// <summary>
/// The user message (<see cref="Source"/>) that starts each round of a goal after the first: the goal and the reviewer's reason, written to stand on its own so it
/// still makes sense after a compaction or a restart.
/// </summary>
public static class GoalMessage
{
    public const string Source = "goal";

    public static string Text(string goal, string reviewerReason) => $"""
        Your goal: {goal}

        A reviewer checked the work against the goal and found that it does not hold yet. The reviewer's reason:
        {reviewerReason}

        Carry on with the work until the goal holds.
        """;
}
