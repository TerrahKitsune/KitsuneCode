namespace KitsuneCode.Core.Agent;

public static class ExitCode
{
    public const int Ok = 0;
    public const int Failure = 1;
    public const int Usage = 2;
    public const int Limit = 3;

    /// <summary><c>kc wait</c> and <c>kc send --wait</c>: the session stopped to ask for input.</summary>
    public const int InputPending = 4;

    /// <summary><c>kc wait</c> and <c>kc send --wait</c>: the timeout ran out first.</summary>
    public const int Timeout = 5;

    /// <summary>The run ended because the context is full and compaction can't make room (finish reason <c>context</c>).</summary>
    public const int Context = 6;
    public const int Cancelled = 130;
}
