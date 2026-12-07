namespace KitsuneCode.Core.Agent;

/// <summary>How a review ended. The first three are the reviewer's answer; <see cref="NoAnswer"/> is kc saying the reviewer gave none.</summary>
public enum ReviewVerdict
{
    /// <summary>The text holds for the work.</summary>
    Complete,

    /// <summary>The text does not hold yet, or the reviewer could not show that it does.</summary>
    Incomplete,

    /// <summary>The agent and tools at hand have no way to do or to check what the text asks for.</summary>
    Impossible,

    /// <summary>The reviewer stopped without answering, even when asked once more, or could not finish.</summary>
    NoAnswer,
}
