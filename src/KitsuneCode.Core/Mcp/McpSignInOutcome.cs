namespace KitsuneCode.Core.Mcp;

/// <summary>Why a connect did not get through a server's sign-in.</summary>
internal enum McpSignInOutcome
{
    /// <summary>No sign-in was needed, or it went through.</summary>
    None,

    /// <summary>A sign-in was needed and none could be started here: a connect in the background, a headless run, a sub-agent.</summary>
    NotHere,

    /// <summary>The browser was opened and the person did not finish: it timed out, or the authorization server sent an error back.</summary>
    NotFinished,

    /// <summary>The saved redirect port is taken by another program: the client registers again with a new one.</summary>
    PortBusy,
}
